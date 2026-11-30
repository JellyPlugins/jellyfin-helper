using System.IO.Abstractions.TestingHelpers;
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

    private static TrainingObservationIdentityStore Store(MockFileSystem files, string path)
        => new(path, files, (target, contents) => files.File.WriteAllText(target, contents));

    private static TrainingExample Example(Guid observation, Guid? user = null) => new()
    {
        UserId = user ?? User, ObservationId = observation, HasStableObservationId = true, IsObserved = true,
        Features = new() { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, GenreSimilarity = .4 },
        Label = .8, SampleWeight = .7, GeneratedAtUtc = new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc)
    };
}
