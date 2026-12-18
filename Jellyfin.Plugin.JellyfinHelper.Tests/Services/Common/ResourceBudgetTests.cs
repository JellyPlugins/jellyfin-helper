using System.Reflection;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Common;

/// <summary>Capacity deferral is non-destructive: no truncated population, model replacement or discarded history.</summary>
public sealed class ResourceBudgetTests
{
    [Fact]
    public void VerifiedArcAdmissionAndDiagnosticsRoundTripRetainAllContainerAndHeapGuards()
    {
        var charge = "100000000";
        var files = new Dictionary<string, string>
        {
            ["/proc/meminfo"] = "MemTotal: 65614552 kB\nMemAvailable: 65536 kB\n",
            ["/proc/self/cgroup"] = "0::/helper\n",
            ["/proc/self/mountinfo"] = "24 1 0:22 / /sys/fs/cgroup rw - cgroup2 cgroup rw\n",
            ["/sys/fs/cgroup/helper/memory.max"] = "1073741824",
            ["/sys/fs/cgroup/memory.max"] = "max",
            ["/proc/spl/kstat/zfs/arcstats"] = "name type data\nsize 4 2147483648\nc_min 4 1073741824\nmru_evictable_data 4 1073741824\nmru_evictable_metadata 4 0\nmfu_evictable_data 4 0\nmfu_evictable_metadata 4 0\n"
        };
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 1, 1073741824, 4),
            () => RuntimeResourceSampler.CaptureLinuxMemory(path => path == "/sys/fs/cgroup/helper/memory.current" ? charge : files.GetValueOrDefault(path)), new FixedBudgetClock());
        var resources = new ResourceBudget(sampler);
        resources.RequireCapacity();
        var sample = resources.Capture();
        Assert.Equal(973741824, sample.HeadroomBytes);
        Assert.Equal(1073741824, sample.ZfsReclaimableBytes);
        var json = System.Text.Json.JsonSerializer.Serialize(sample);
        var roundTrip = Assert.IsType<ResourceUsage>(System.Text.Json.JsonSerializer.Deserialize<ResourceUsage>(json));
        Assert.Equal(sample, roundTrip);
        Assert.False(roundTrip.IsPressured);
        Assert.Equal(4, resources.ResponseLimit);
        Assert.Equal(2, resources.WorkerLimit);
        charge = "1070000000";
        Assert.Throws<RuntimeMemoryPressureException>(() => resources.RequireCapacity());
        Assert.Equal(1, resources.Deferrals);
    }

    [Fact]
    public void KnownHeadroomAdmitsReportedHostPressureWithoutIncreasingResponseOrWorkerBudgets()
    {
        var charge = "304942616";
        var sampler = new RuntimeResourceSampler(() => new(4, 61513957376, 67189301248, 304942616, 6442450944, 4),
            () => RuntimeResourceSampler.ParseLinuxMemory("MemTotal: 65614552 kB\nMemAvailable: 5542328 kB\n", "6442450944", charge), new FixedBudgetClock());
        var resources = new ResourceBudget(sampler);
        resources.RequireCapacity();
        Assert.Equal(5675343872, resources.Capture().HeadroomBytes);
        Assert.Equal(4, resources.ResponseLimit);
        Assert.Equal(2, resources.WorkerLimit);
        Assert.Equal(0, resources.Deferrals);
        charge = "6200000000";
        Assert.Throws<RuntimeMemoryPressureException>(() => resources.RequireCapacity());
        Assert.Equal(1, resources.Deferrals);
        charge = "304942616";
        resources.RequireCapacity();
        Assert.Equal(1, resources.Deferrals);
    }

    [Theory]
    [InlineData("gc-bounded")]
    [InlineData("heap-current")]
    [InlineData(null)]
    public void HeadroomCannotOverrideUnknownOrGcOnlyPressureEvidence(string? evidence)
    {
        var resources = new ResourceBudget(() => new ResourceUsage(99, 100, 1, 6442450944, 4)
        {
            MemoryEvidence = evidence, HeadroomBytes = 5675343872, HasHeadroomReserve = true
        });
        Assert.Throws<RuntimeMemoryPressureException>(() => resources.RequireCapacity());
        Assert.Equal(1, resources.Deferrals);
    }

    [Fact]
    public void FreshCapacityAdmissionCannotReuseTheHealthyPreReadOsSample()
    {
        var free = 900L;
        var systemProbes = 0;
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 1, 1000, 4), () => { systemProbes++; return new(1000, free); }, new FixedBudgetClock());
        var resources = new ResourceBudget(sampler);
        resources.RequireCapacity();
        free = 10;
        resources.RequireCapacityBeforeCatalogRead();
        Assert.Equal(1, systemProbes);
        Assert.Equal(0, resources.Deferrals);
        Assert.Throws<RuntimeMemoryPressureException>(() => resources.RequireCapacity());
        Assert.Equal(2, systemProbes);
        Assert.Equal(1, resources.Deferrals);
        Assert.Throws<RuntimeMemoryPressureException>(() => resources.RequireCapacityBeforeCatalogRead());
        Assert.Equal(2, systemProbes);
        Assert.Equal(2, resources.Deferrals);
        free = 900;
        resources.RequireCapacity();
        Assert.Equal(3, systemProbes);
        Assert.Equal(2, resources.Deferrals);
    }

    [Fact]
    public void DiagnosticsAndResponseAndWorkerLimitsNeverUseThePreReadOsCache()
    {
        var allowance = 2147483648L;
        var processors = 8;
        var free = 900L;
        var systemProbes = 0;
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 1, 8589934592, processors), () =>
        {
            systemProbes++;
            return new(1000, free) { AllowanceBytes = allowance };
        }, new FixedBudgetClock());
        var resources = new ResourceBudget(sampler);
        Assert.False(resources.Capture().IsPressured);
        allowance = 268435456;
        Assert.Equal(1, resources.ResponseLimit);
        allowance = 2147483648;
        processors = 2;
        Assert.Equal(1, resources.WorkerLimit);
        allowance = 268435456;
        processors = 8;
        Assert.Equal(1, resources.WorkerLimit);
        free = 10;
        var diagnostic = resources.Capture();
        Assert.True(diagnostic.IsPressured);
        Assert.Equal("os-current", diagnostic.MemoryEvidence);
        Assert.Equal(5, systemProbes);
    }

    [Fact]
    public void ANullInjectedSourceCannotSilentlyFallBackToUnrelatedHostMeasurements()
    {
        Assert.Throws<ArgumentNullException>(() => new ResourceBudget((RuntimeResourceSampler)null!));
        Assert.Throws<ArgumentNullException>(() => new ResourceBudget((Func<ResourceUsage>)null!));
    }

    private sealed class FixedBudgetClock : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }

    [Fact]
    public void APressuredConcurrentWaiterCannotRemoveAModelAlreadyBeingBuilt()
    {
        using var entered = new ManualResetEventSlim();
        var samples = 0;
        var pressured = 0;
        var resources = new ResourceBudget(() =>
        {
            var load = Volatile.Read(ref pressured) == 0 ? 0 : 99;
            if (Interlocked.Increment(ref samples) == 2) entered.Set();
            return new ResourceUsage(load, 100, 0, 2_147_483_648, 8);
        });
        using var global = new EnsembleScoringStrategy();
        using var registry = new PerUserEnsembleRegistry(global, null, null, new(.15, .65, .1), Mock.Of<IPluginLogService>()) { MaximumResidentModels = 1, Resources = resources };
        var owner = Guid.NewGuid();
        EnsembleScoringStrategy? first = null;
        EnsembleScoringStrategy? second = null;
        Exception? firstError = null;
        Exception? secondError = null;
        var initial = new Thread(() => firstError = Record.Exception(() => first = registry.GetOrCreateTrainableEnsembleForUser(owner))) { IsBackground = true };
        var joining = new Thread(() => secondError = Record.Exception(() => second = registry.GetOrCreateTrainableEnsembleForUser(owner))) { IsBackground = true };
        var bounds = Assert.IsType<Lock>(typeof(PerUserEnsembleRegistry).GetField("_blendBoundsLock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(registry));
        try
        {
            using (bounds.EnterScope())
            {
                initial.Start();
                Assert.True(entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
                Volatile.Write(ref pressured, 1);
                joining.Start();
                Assert.True(SpinWait.SpinUntil(() => (joining.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) != 0, TimeSpan.FromSeconds(5)));
            }

            Assert.True(initial.Join(TimeSpan.FromSeconds(5)));
            Assert.True(joining.Join(TimeSpan.FromSeconds(5)));
            Assert.Null(firstError);
            Assert.Null(secondError);
            Assert.NotNull(first);
            Assert.Same(first, second);
            Assert.Equal(1, registry.ResidentModelCount);
            Assert.Same(first, registry.GetOrCreateTrainableEnsembleForUser(owner));
            Assert.Throws<RuntimeMemoryPressureException>(() => registry.GetOrCreateTrainableEnsembleForUser(Guid.NewGuid()));
            Assert.Equal(1, registry.ResidentModelCount);
        }
        finally
        {
            if (initial.IsAlive) initial.Join(TimeSpan.FromSeconds(5));
            if (joining.IsAlive) joining.Join(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void RejectedLazyMaterializationReleasesItsReservationForAnotherUser()
    {
        var samples = 0;
        var pressured = true;
        var resources = new ResourceBudget(() => new ResourceUsage(++samples == 1 || !pressured ? 0 : 99, 100, 0, 2_147_483_648, 8));
        using var global = new EnsembleScoringStrategy();
        using var registry = new PerUserEnsembleRegistry(global, null, null, new(.15, .65, .1), Mock.Of<IPluginLogService>()) { MaximumResidentModels = 1, Resources = resources };
        var first = Guid.NewGuid();
        Assert.Throws<RuntimeMemoryPressureException>(() => registry.GetOrCreateTrainableEnsembleForUser(first));
        Assert.Equal(0, registry.ResidentModelCount);
        pressured = false;
        var recovered = registry.GetOrCreateTrainableEnsembleForUser(Guid.NewGuid());
        Assert.NotNull(recovered);
        Assert.Equal(1, registry.ResidentModelCount);
    }

    [Fact]
    public void EngineFactoryDefaultBudgetIsStableAndExplicitPressureOverridesStillApply()
    {
        var defaults = EngineTestFactory.Create();
        using var engine = defaults.Engine;
        Assert.False(engine.Resources.Capture().IsPressured);
        Assert.Equal(4, engine.Resources.WorkerLimit);
        var pressure = new ResourceBudget(() => new ResourceUsage(99, 100, 0, 2_147_483_648, 8));
        var overridden = EngineTestFactory.Create(resources: pressure);
        using var pressuredEngine = overridden.Engine;
        Assert.Same(pressure, pressuredEngine.Resources);
        Assert.Throws<RuntimeMemoryPressureException>(() => pressuredEngine.GetAllRecommendations(20, TestContext.Current.CancellationToken));
    }
    [Fact]
    public void PressureDefersAFullBatchBeforeInventoryReadsOrGenerationSeedWrites()
    {
        var resources = new ResourceBudget(() => new ResourceUsage(99, 100, 0, 2_147_483_648, 8));
        var harness = EngineTestFactory.Create(resources: resources);
        using var engine = harness.Engine;
        var sequence = engine.GetType().GetField("_batchGeneration", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var before = sequence.GetValue(engine);
        Assert.Throws<RuntimeMemoryPressureException>(() => engine.GetAllRecommendations(20, TestContext.Current.CancellationToken));
        Assert.Equal(before, sequence.GetValue(engine));
        harness.LibraryManager.Verify(library => library.GetItemList(It.IsAny<MediaBrowser.Controller.Entities.InternalItemsQuery>()), Times.Never);
        harness.WatchHistory.Verify(history => history.GetAllUserWatchProfiles(), Times.Never);
        Assert.Equal(1, resources.Deferrals);
    }

    [Fact]
    public void ResidentModelCapacityKeepsExistingModelsAndDefersNewMaterialization()
    {
        using var global = new EnsembleScoringStrategy();
        using var registry = new PerUserEnsembleRegistry(global, null, null, new EnsembleBlendBounds(.15, .65, .1), Mock.Of<IPluginLogService>())
        {
            MaximumResidentModels = 2,
            Resources = new ResourceBudget(() => new ResourceUsage(0, 100, 0, 2_147_483_648, 8))
        };
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var one = registry.GetOrCreateTrainableEnsembleForUser(first);
        var two = registry.GetOrCreateTrainableEnsembleForUser(second);
        Assert.Throws<ResidentModelCapacityException>(() => registry.GetOrCreateTrainableEnsembleForUser(Guid.NewGuid()));
        Assert.Same(one, registry.GetOrCreateTrainableEnsembleForUser(first));
        Assert.Same(two, registry.GetOrCreateTrainableEnsembleForUser(second));
        Assert.Equal(2, registry.ResidentModelCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFullResidentQuotaDoesNotTurnGlobalPressureOrUnexpectedAdmissionErrorsIntoSharedScoring(bool unexpectedFailure)
    {
        var pressured = false;
        var cause = new InvalidOperationException("Unexpected admission failure.");
        var resources = new ResourceBudget(() =>
        {
            if (pressured && unexpectedFailure) throw cause;
            return new ResourceUsage(pressured ? 99 : 0, 100, 0, 2147483648, 4);
        });
        using var global = new EnsembleScoringStrategy();
        var fileSystem = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var root = Path.Join(Path.GetTempPath(), "opencode", "virtual-model-pressure-" + Guid.NewGuid().ToString("N"));
        fileSystem.Directory.CreateDirectory(root);
        using var registry = new PerUserEnsembleRegistry(global, null, root, new(.15, .65, .1), Mock.Of<IPluginLogService>(), fileSystem: fileSystem)
        {
            MaximumResidentModels = 1, Resources = resources
        };
        var existing = Guid.NewGuid();
        var rejected = Guid.NewGuid();
        var retained = registry.GetOrCreateTrainableEnsembleForUser(existing);
        var model = Path.Join(root, $"ml_weights_{rejected:N}.json");
        var original = System.Text.Json.JsonSerializer.Serialize(global.LearnedStrategy.CapturePredictionSnapshot().ExportParameters());
        fileSystem.File.WriteAllText(model, original);
        pressured = true;
        var error = unexpectedFailure
            ? Assert.Throws<InvalidOperationException>(() => registry.GetScoringStrategyForUser(rejected))
            : Assert.Throws<RuntimeMemoryPressureException>(() => registry.GetScoringStrategyForUser(rejected));
        if (unexpectedFailure) Assert.Same(cause, error);
        else Assert.Contains("runtime memory pressure", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, registry.ResidentModelCount);
        Assert.Same(retained, registry.GetOrCreateTrainableEnsembleForUser(existing));
        Assert.Equal(original, fileSystem.File.ReadAllText(model));
        Assert.Equal(unexpectedFailure ? 0 : 1, resources.Deferrals);
    }

    [Fact]
    public void TraktResultAndBackoffCapacityNeverDiscardAdmittedUsersCooldownsOrGrowWithoutBound()
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var cache = new TraktCacheService(() => now) { MaximumUserEntries = 2 };
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        foreach (var user in new[] { first, second, third })
        {
            now = now.AddSeconds(1);
            cache.SetPersonal(user, new DiscoveryResult { UserId = user });
            cache.SetTrending(user, new DiscoveryResult { UserId = user });
        }

        Assert.Equal(2, cache.CaptureStatistics().PersonalEntries);
        Assert.Equal(2, cache.CaptureStatistics().TrendingEntries);
        Assert.Null(cache.GetPersonal(first, TimeSpan.FromHours(12)));
        cache.MarkPersonalFailed(first, TimeSpan.FromSeconds(90));
        cache.MarkPersonalFailed(second, TimeSpan.FromSeconds(90));
        Assert.Null(cache.ReservePersonal(third));
        Assert.True(cache.IsPersonalBackoffActive(first));
        Assert.True(cache.IsPersonalBackoffActive(second));
        now = now.AddSeconds(91);
        var reservation = Assert.IsType<Guid>(cache.ReservePersonal(third));
        Assert.Equal(1, cache.CaptureStatistics().ActivePersonalReservations);
        cache.ReleasePersonal(reservation);
        Assert.Equal(0, cache.CaptureStatistics().ActivePersonalReservations);
    }

    [Fact]
    public void InvalidZeroCapacitiesCannotEnterUnboundedAdmissionLoops()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TraktCacheService { MaximumUserEntries = 0 });
        using var global = new EnsembleScoringStrategy();
        Assert.Throws<ArgumentOutOfRangeException>(() => new PerUserEnsembleRegistry(global, null, null, new(.15, .65, .1), Mock.Of<IPluginLogService>()) { MaximumResidentModels = 0 });
    }
}
