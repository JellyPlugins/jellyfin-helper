using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Common;

/// <summary>Current pressure, GC-sample expiry and container limits without manipulating real host load or forcing GC.</summary>
public sealed class RuntimeResourceSamplerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CurrentProcessCgroupAndItsAncestorsAreSampledInsteadOfOnlyTheHostMountRoot(bool unified)
    {
        var files = new Dictionary<string, string>
        {
            ["/proc/meminfo"] = "MemTotal: 1000 kB\nMemAvailable: 900 kB\n",
            ["/proc/self/cgroup"] = unified ? "0::/system.slice/jellyfin.service\n" : "7:cpu,cpuacct:/services/jellyfin\n8:memory:/services/jellyfin\n",
            ["/proc/self/mountinfo"] = unified
                ? "24 1 0:22 / /sys/fs/cgroup rw,nosuid,nodev,noexec,relatime - cgroup2 cgroup rw\n"
                : "24 1 0:22 /services /sys/fs/cgroup/memory rw,nosuid,nodev,noexec,relatime - cgroup cgroup rw,memory\n"
        };
        if (unified)
        {
            files["/sys/fs/cgroup/system.slice/jellyfin.service/memory.max"] = "max";
            files["/sys/fs/cgroup/system.slice/jellyfin.service/memory.current"] = "1000";
            files["/sys/fs/cgroup/system.slice/memory.max"] = "100000";
            files["/sys/fs/cgroup/system.slice/memory.current"] = "90000";
        }
        else
        {
            files["/sys/fs/cgroup/memory/jellyfin/memory.limit_in_bytes"] = "100000";
            files["/sys/fs/cgroup/memory/jellyfin/memory.usage_in_bytes"] = "90000";
        }

        var system = RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path));
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 1024000, 1, 1024000, 8), () => system, () => DateTime.UtcNow);
        Assert.True(sampler.Capture().IsPressured);
        Assert.Equal(100000, sampler.Capture().AvailableMemoryBytes);
        Assert.Equal("os-container-current", sampler.Capture().MemoryEvidence);
    }

    [Fact]
    public void APressuredParentCgroupDoesNotEraseTheSmallerLeafHeapAllowance()
    {
        var files = new Dictionary<string, string>
        {
            ["/proc/meminfo"] = "MemTotal: 1000 kB\nMemAvailable: 900 kB\n",
            ["/proc/self/cgroup"] = "0::/services/helper\n",
            ["/proc/self/mountinfo"] = "24 1 0:22 / /sys/fs/cgroup rw - cgroup2 cgroup rw\n",
            ["/sys/fs/cgroup/services/helper/memory.max"] = "100000",
            ["/sys/fs/cgroup/services/helper/memory.current"] = "1000",
            ["/sys/fs/cgroup/services/memory.max"] = "200000",
            ["/sys/fs/cgroup/services/memory.current"] = "190000"
        };
        var system = RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path));
        Assert.NotNull(system);
        Assert.Equal(200000, system.Value.TotalBytes);
        Assert.Equal(10000, system.Value.AvailableBytes);
        Assert.Equal(100000, system.Value.AllowanceBytes);
    }

    [Fact]
    public void EscapedAndRootedCgroupMountsResolveOnlyTheProcessesOwnHierarchy()
    {
        var files = new Dictionary<string, string>
        {
            ["/proc/meminfo"] = "MemTotal: 1000 kB\nMemAvailable: 900 kB\n",
            ["/proc/self/cgroup"] = "0::/containers/helper\n",
            ["/proc/self/mountinfo"] = "24 1 0:22 /containers /sys/fs/cgroup\\040limited rw - cgroup2 cgroup rw\n",
            ["/sys/fs/cgroup limited/helper/memory.max"] = "100000",
            ["/sys/fs/cgroup limited/helper/memory.current"] = "99000"
        };
        var system = RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path));
        Assert.NotNull(system);
        Assert.Equal(100000, system.Value.TotalBytes);
        Assert.Equal(1000, system.Value.AvailableBytes);
    }

    [Theory]
    [InlineData("0::/../../foreign\n", "24 1 0:22 / /sys/fs/cgroup rw - cgroup2 cgroup rw\n")]
    [InlineData("0::/other/helper\n", "24 1 0:22 /services /sys/fs/cgroup rw - cgroup2 cgroup rw\n")]
    [InlineData("invalid", "invalid")]
    [InlineData("0::/helper\n", "24 1 0:22 / ../../foreign rw - cgroup2 cgroup rw\n")]
    [InlineData("8:memory:/helper\n", "24 1 0:22 / /sys/fs/cgroup/cpu rw - cgroup cgroup rw,cpu\n")]
    public void InvalidOrUnrelatedCgroupPathsCannotSampleOutsideTheMemoryHierarchy(string membership, string mounts)
    {
        var reads = new List<string>();
        var files = new Dictionary<string, string>
        {
            ["/proc/meminfo"] = "MemTotal: 1000 kB\nMemAvailable: 900 kB\n",
            ["/proc/self/cgroup"] = membership, ["/proc/self/mountinfo"] = mounts
        };
        var system = RuntimeResourceSampler.CaptureLinuxMemory(path => { reads.Add(path); return files.GetValueOrDefault(path); });
        Assert.NotNull(system);
        Assert.Equal(1024000, system.Value.TotalBytes);
        Assert.Equal(1024000, system.Value.AllowanceBytes);
        Assert.DoesNotContain(reads, path => path.Contains("foreign", StringComparison.Ordinal) || path.Contains("/other/", StringComparison.Ordinal));
    }

    [Fact]
    public void AContainerNamespaceRootUsesItsMountedMemoryRootAndDoesNotWalkAboveIt()
    {
        var reads = new List<string>();
        var files = new Dictionary<string, string>
        {
            ["/proc/meminfo"] = "MemTotal: 1000 kB\nMemAvailable: 900 kB\n",
            ["/proc/self/cgroup"] = "0::/\n",
            ["/proc/self/mountinfo"] = "24 1 0:22 /containers/helper /sys/fs/own-memory rw - cgroup2 cgroup rw\n",
            ["/sys/fs/own-memory/memory.max"] = "100000", ["/sys/fs/own-memory/memory.current"] = "95000"
        };
        var system = RuntimeResourceSampler.CaptureLinuxMemory(path => { reads.Add(path); return files.GetValueOrDefault(path); });
        Assert.NotNull(system);
        Assert.Equal(100000, system.Value.TotalBytes);
        Assert.Equal(5000, system.Value.AvailableBytes);
        Assert.DoesNotContain("/sys/fs/memory.max", reads);
        Assert.DoesNotContain("/sys/fs/cgroup/memory.max", reads);
    }

    [Fact]
    public void MissingOptionalKernelFilesAreUnavailableEvidenceRatherThanAnAdmissionException()
    {
        var path = Path.Join(Path.GetTempPath(), "opencode", "resource-reader-" + Guid.NewGuid().ToString("N"));
        Assert.Null(RuntimeResourceSampler.ReadOptional(path));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            File.WriteAllText(path, "current observation");
            Assert.Equal("current observation", RuntimeResourceSampler.ReadOptional(path));
            Assert.Null(RuntimeResourceSampler.CaptureLinuxMemory(_ => null));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void CurrentHostPressureCannotBeHiddenByLowUsageInsideASmallerContainer()
    {
        var system = RuntimeResourceSampler.ParseLinuxMemory("MemTotal: 1000 kB\nMemAvailable: 10 kB\n", "100000", "1000");
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 1024000, 1, 1024000, 8), () => system, () => DateTime.UtcNow);
        var usage = sampler.Capture();
        Assert.True(usage.IsPressured);
        Assert.Equal(100000, usage.AvailableMemoryBytes);
    }

    [Fact]
    public void MissingContainerUsageDoesNotRemoveItsKnownHeapAllowance()
    {
        var system = RuntimeResourceSampler.ParseLinuxMemory("MemTotal: 1000 kB\nMemAvailable: 900 kB\n", "100000", null);
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 1024000, 80000, 1024000, 8), () => system, () => DateTime.UtcNow);
        Assert.Equal(100000, sampler.Capture().AvailableMemoryBytes);
        Assert.True(sampler.Capture().IsPressured);
    }

    [Fact]
    public void CurrentOsPressureUsesItsOwnDomainInsteadOfAnUnrelatedGcThreshold()
    {
        var sampler = new RuntimeResourceSampler(() => new(4, 99, 100, 1, 1000, 8), () => new(1000, 900), () => DateTime.UtcNow);
        Assert.False(sampler.Capture().IsPressured);
        Assert.Equal(1000, sampler.Capture().MemoryThresholdBytes);
    }

    [Fact]
    public void AnUnchangedOldGcObservationCannotRejectARecoveredCurrentHeapForever()
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var sampler = new RuntimeResourceSampler(() => new(4, 99, 100, 1, 1000, 8), () => null, () => now);
        Assert.True(sampler.Capture().IsPressured);
        now += RuntimeResourceSampler.GcObservationLifetime + TimeSpan.FromSeconds(1);
        var recovered = sampler.Capture();
        Assert.False(recovered.IsPressured);
        Assert.Equal("heap-current", recovered.MemoryEvidence);
        Assert.Equal(1, recovered.HeapBytes);
    }

    [Fact]
    public void CurrentOsPressureStillRejectsWorkAndRecoveryIsVisibleWithoutAnotherCollection()
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var free = 1L;
        var sampler = new RuntimeResourceSampler(() => new(4, 99, 100, 1, 100, 8), () => new(100, free), () => now);
        now += TimeSpan.FromMinutes(10);
        var resources = new ResourceBudget(sampler.Capture);
        Assert.Throws<InvalidOperationException>(() => resources.RequireCapacity());
        free = 99;
        resources.RequireCapacity();
        Assert.Equal("os-current", resources.Capture().MemoryEvidence);
        Assert.Equal(1, resources.Deferrals);
    }

    [Fact]
    public void CurrentHeapPressureRemainsActiveAfterTheGcSystemSampleExpires()
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var sampler = new RuntimeResourceSampler(() => new(4, 99, 100, 800, 1000, 1), () => null, () => now);
        sampler.Capture();
        now += TimeSpan.FromMinutes(1);
        Assert.True(sampler.Capture().IsPressured);
        Assert.Equal("heap-current", sampler.Capture().MemoryEvidence);
    }

    [Theory]
    [InlineData("max", "20", 1024000, 921600)]
    [InlineData("100000", "90000", 100000, 10000)]
    [InlineData("100000", "110000", 100000, 0)]
    [InlineData("2000000", "90000", 1024000, 921600)]
    [InlineData("100000", "bad", 1024000, 921600)]
    public void LinuxPressureUsesTheSmallerRealContainerAllowance(string limit, string usage, long expectedTotal, long expectedFree)
    {
        var sample = RuntimeResourceSampler.ParseLinuxMemory("MemTotal:       1000 kB\nMemAvailable:    900 kB\n", limit, usage);
        Assert.NotNull(sample);
        Assert.Equal(expectedTotal, sample.Value.TotalBytes);
        Assert.Equal(expectedFree, sample.Value.AvailableBytes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("MemTotal: x kB\nMemAvailable: 900 kB\n")]
    [InlineData("MemTotal: 100 kB\nMemAvailable: 900 kB\n")]
    [InlineData("MemTotal: 9223372036854775807 kB\nMemAvailable: 1 kB\n")]
    [InlineData("MemTotal: 1000 kB\n")]
    [InlineData("MemTotal: 1000 MB\nMemAvailable: 900 kB\n")]
    [InlineData("MemTotal: 1000\nMemAvailable: 900 kB\n")]
    [InlineData("MemTotal: 1000 kB\nMemAvailable: -1 kB\n")]
    public void MalformedOrImpossibleOsMeasurementsCannotCreateFalsePressure(string? memory)
        => Assert.Null(RuntimeResourceSampler.ParseLinuxMemory(memory, "max", "0"));

    [Fact]
    public void ACurrentOsAllowanceDoesNotDependOnAnAvailableGcMemorySample()
    {
        var sampler = new RuntimeResourceSampler(() => new(0, 0, 0, 1, 0, 4), () => new(1000, 900), () => DateTime.UtcNow);
        var usage = sampler.Capture();
        Assert.Equal(1000, usage.AvailableMemoryBytes);
        Assert.Equal(100, usage.MemoryLoadBytes);
        Assert.False(usage.IsPressured);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("0::/helper\n", null)]
    [InlineData("0::/helper\n", "24 1 0:22 / /sys/fs/cgroup rw - cgroup2\n")]
    [InlineData("0::/helper\n", "24 1 0:22 / /sys/fs/cgroup rw - cgroup other rw\n")]
    [InlineData("0::/helper\n", "24 1 0:22 / sys/fs/cgroup rw - cgroup2 cgroup rw\n")]
    public void MissingOrMalformedProcessMountDescriptionsFallBackToOnlyTheStandardMemoryRoots(string? membership, string? mounts)
    {
        var files = new Dictionary<string, string>
        {
            ["/proc/meminfo"] = "MemTotal: 1000 kB\nMemAvailable: 900 kB\n",
            ["/sys/fs/cgroup/memory.max"] = "0", ["/sys/fs/cgroup/memory.current"] = "0"
        };
        var sample = RuntimeResourceSampler.CaptureLinuxMemory(path => path switch { "/proc/self/cgroup" => membership, "/proc/self/mountinfo" => mounts, _ => files.GetValueOrDefault(path) });
        Assert.NotNull(sample);
        Assert.Equal(1024000, sample.Value.TotalBytes);
        Assert.Equal(921600, sample.Value.AvailableBytes);
    }

    [Fact]
    public void ANewCollectionRenewsOnlyTheGcFallbackAndClockRollbackDoesNotPinOldPressure()
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var index = 4L;
        var sampler = new RuntimeResourceSampler(() => new(index, 99, 100, 1, 1000, 8), () => null, () => now);
        Assert.True(sampler.Capture().IsPressured);
        now += TimeSpan.FromMinutes(1);
        Assert.False(sampler.Capture().IsPressured);
        index++;
        Assert.True(sampler.Capture().IsPressured);
        now -= TimeSpan.FromMinutes(1);
        Assert.False(sampler.Capture().IsPressured);
    }

    [Fact]
    public void ProductionSamplerReturnsFiniteReadOnlyMeasurementsOnThisPlatform()
    {
        var usage = new RuntimeResourceSampler().Capture();
        Assert.True(usage.HeapBytes >= 0);
        Assert.True(usage.AvailableMemoryBytes >= 0);
        Assert.True(usage.ProcessorCount > 0);
        Assert.NotNull(usage.MemoryEvidence);
    }
}
