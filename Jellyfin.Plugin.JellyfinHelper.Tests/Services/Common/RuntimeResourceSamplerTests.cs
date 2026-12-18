using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Common;

/// <summary>Current pressure, GC-sample expiry and container limits without manipulating real host load or forcing GC.</summary>
public sealed class RuntimeResourceSamplerTests
{
    [Theory]
    [InlineData("/sys/fs/cgroup", false)]
    [InlineData("/sys/fs/own-memory", false)]
    [InlineData("/sys/fs/cgroup", true)]
    [InlineData("/sys/fs/own-memory", true)]
    public void RealV2RootWithoutMemoryInterfacesPreservesMeasuredHeadroomAtAnyMountPoint(string mountPoint, bool arc)
    {
        var files = arc ? ArcHeadroomFiles() : HeadroomFiles();
        files["/proc/self/mountinfo"] = $"24 1 0:22 / {mountPoint} rw - cgroup2 cgroup rw\n";
        files[mountPoint + "/helper/memory.max"] = "6442450944";
        files[mountPoint + "/helper/memory.current"] = "304942616";
        var reads = new List<string>();
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 304942616, 6442450944, 4),
            () => RuntimeResourceSampler.CaptureLinuxMemory(path => { reads.Add(path); return files.GetValueOrDefault(path); }), new SamplerClock());
        var sample = sampler.Capture();
        Assert.False(files.ContainsKey(mountPoint + "/memory.max"));
        Assert.False(files.ContainsKey(mountPoint + "/memory.current"));
        Assert.Contains(mountPoint + "/memory.max", reads);
        Assert.Contains(mountPoint + "/memory.current", reads);
        Assert.Equal(arc ? 1073741824L : 5675343872L, sample.HeadroomBytes);
        Assert.Equal(6442450944, sample.AvailableMemoryBytes);
        Assert.False(sample.IsPressured);
    }

    [Theory]
    [InlineData("/sys/fs/cgroup", false, false)]
    [InlineData("/sys/fs/own-memory", false, false)]
    [InlineData("/sys/fs/cgroup", true, false)]
    [InlineData("/sys/fs/own-memory", true, false)]
    [InlineData("/sys/fs/cgroup", false, true)]
    [InlineData("/sys/fs/own-memory", false, true)]
    [InlineData("/sys/fs/cgroup", true, true)]
    [InlineData("/sys/fs/own-memory", true, true)]
    public void UnreadableRealV2RootLimitCannotAdmitDespiteHealthyLeafAndReadableRootUsage(string mountPoint, bool arc, bool denied)
    {
        var files = arc ? ArcHeadroomFiles() : HeadroomFiles();
        files["/proc/self/mountinfo"] = $"24 1 0:22 / {mountPoint} rw - cgroup2 cgroup rw\n";
        files[mountPoint + "/helper/memory.max"] = "6442450944";
        files[mountPoint + "/helper/memory.current"] = "304942616";
        files[mountPoint + "/memory.current"] = "304942616";
        var reads = new List<string>();
        string Read(string path)
        {
            reads.Add(path);
            if (path == mountPoint + "/memory.max")
            {
                if (denied) throw new UnauthorizedAccessException("Root limit is unreadable.");
                throw new IOException("Root limit read failed.");
            }

            return files.TryGetValue(path, out var content) ? content : throw new FileNotFoundException("No memory interface.");
        }

        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 304942616, 6442450944, 4),
            () => RuntimeResourceSampler.CaptureLinuxMemory(path => RuntimeResourceSampler.ReadEvidence(path, Read)), new SamplerClock());
        var sample = sampler.Capture();
        Assert.Null(sample.HeadroomBytes);
        Assert.Equal(6442450944, sample.AvailableMemoryBytes);
        Assert.Equal(arc ? 67122192384L : 61513957376L, sample.MemoryLoadBytes);
        Assert.Equal(67189301248, sample.MemoryThresholdBytes);
        Assert.Equal("os-current", sample.MemoryEvidence);
        Assert.True(sample.IsPressured);
        Assert.Equal(arc ? 1073741824L : (long?)null, sample.ZfsReclaimableBytes);
        Assert.Equal(1, reads.Count(path => path == mountPoint + "/memory.max"));
        Assert.Equal(1, reads.Count(path => path == mountPoint + "/memory.current"));
        Assert.All(reads.GroupBy(path => path), group => Assert.Single(group));
    }

    [Theory]
    [InlineData("/sys/fs/cgroup", false, false)]
    [InlineData("/sys/fs/own-memory", false, true)]
    [InlineData("/sys/fs/cgroup", true, true)]
    [InlineData("/sys/fs/own-memory", true, false)]
    public void ConfirmedAbsentRealV2RootLimitPreservesHeadroomThroughEvidenceReader(string mountPoint, bool arc, bool missingDirectory)
    {
        var files = arc ? ArcHeadroomFiles() : HeadroomFiles();
        files["/proc/self/mountinfo"] = $"24 1 0:22 / {mountPoint} rw - cgroup2 cgroup rw\n";
        files[mountPoint + "/helper/memory.max"] = "6442450944";
        files[mountPoint + "/helper/memory.current"] = "304942616";
        var reads = new List<string>();
        string Read(string path)
        {
            reads.Add(path);
            if (files.TryGetValue(path, out var content)) return content;
            if (missingDirectory) throw new DirectoryNotFoundException("No memory interface directory.");
            throw new FileNotFoundException("No memory interface.");
        }

        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 304942616, 6442450944, 4),
            () => RuntimeResourceSampler.CaptureLinuxMemory(path => RuntimeResourceSampler.ReadEvidence(path, Read)), new SamplerClock());
        var sample = sampler.Capture();
        Assert.Equal(arc ? 1073741824L : 5675343872L, sample.HeadroomBytes);
        Assert.Equal(6442450944, sample.AvailableMemoryBytes);
        Assert.False(sample.IsPressured);
        Assert.Equal(1, reads.Count(path => path == mountPoint + "/memory.max"));
        Assert.Equal(1, reads.Count(path => path == mountPoint + "/memory.current"));
        Assert.All(reads.GroupBy(path => path), group => Assert.Single(group));
    }

    [Theory]
    [InlineData("/", false)]
    [InlineData("/", true)]
    [InlineData("/docker/xyz", false)]
    [InlineData("/docker/xyz", true)]
    public void ProcessNamespaceRootCannotProveHiddenAncestorHeadroomEvenWithHealthyVisibleFiniteMemory(string mountRoot, bool arc)
    {
        var files = arc ? ArcHeadroomFiles() : HeadroomFiles();
        files["/proc/self/cgroup"] = "0::/\n";
        files["/proc/self/mountinfo"] = $"24 1 0:22 {mountRoot} /sys/fs/cgroup rw - cgroup2 cgroup rw\n";
        files["/sys/fs/cgroup/memory.max"] = "6442450944";
        files["/sys/fs/cgroup/memory.current"] = "304942616";
        var reads = new List<string>();
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 304942616, 6442450944, 4),
            () => RuntimeResourceSampler.CaptureLinuxMemory(path => { reads.Add(path); return files.GetValueOrDefault(path); }), new SamplerClock());
        var sample = sampler.Capture();
        Assert.Null(sample.HeadroomBytes);
        Assert.Equal(6442450944, sample.AvailableMemoryBytes);
        Assert.True(sample.IsPressured);
        Assert.DoesNotContain("/sys/fs/memory.max", reads);
        Assert.DoesNotContain("/sys/fs/cgroup/helper/memory.max", reads);
        if (arc) Assert.Equal(1073741824, sample.ZfsReclaimableBytes);
    }

    [Theory]
    [InlineData("/", "6442450944", false)]
    [InlineData("/", "max", false)]
    [InlineData("/docker/xyz", "6442450944", false)]
    [InlineData("/docker/xyz", "max", false)]
    [InlineData("/", "6442450944", true)]
    [InlineData("/", "max", true)]
    [InlineData("/docker/xyz", "6442450944", true)]
    [InlineData("/docker/xyz", "max", true)]
    public void HealthyVisibleV2MountRootCannotProveHiddenAncestorsForANestedProcess(string mountRoot, string limit, bool arc)
    {
        var files = arc ? ArcHeadroomFiles() : HeadroomFiles();
        files["/proc/self/cgroup"] = mountRoot == "/" ? "0::/helper\n" : "0::/docker/xyz/helper\n";
        files["/proc/self/mountinfo"] = $"24 1 0:22 {mountRoot} /sys/fs/cgroup rw - cgroup2 cgroup rw\n";
        files["/sys/fs/cgroup/memory.max"] = limit;
        files["/sys/fs/cgroup/memory.current"] = "304942616";
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 304942616, 6442450944, 4),
            () => RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path)), new SamplerClock());
        var sample = sampler.Capture();
        Assert.Null(sample.HeadroomBytes);
        Assert.Equal(6442450944, sample.AvailableMemoryBytes);
        Assert.Equal(arc ? 67122192384L : 61513957376L, sample.MemoryLoadBytes);
        Assert.Equal(67189301248, sample.MemoryThresholdBytes);
        Assert.Equal("os-current", sample.MemoryEvidence);
        Assert.True(sample.IsPressured);
        if (arc) Assert.Equal(1073741824, sample.ZfsReclaimableBytes);
    }

    [Theory]
    [InlineData("6442450944")]
    [InlineData("9223372036854771712")]
    public void HealthyLimitedV1MountRootCannotProveHiddenAncestorsForANestedProcess(string limit)
    {
        var files = new Dictionary<string, string>
        {
            ["/proc/meminfo"] = "MemTotal: 65614552 kB\nMemAvailable: 5542328 kB\n",
            ["/proc/self/cgroup"] = "8:memory:/docker/xyz/helper\n",
            ["/proc/self/mountinfo"] = "24 1 0:22 /docker/xyz /sys/fs/cgroup/memory rw - cgroup cgroup rw,memory\n",
            ["/sys/fs/cgroup/memory/helper/memory.limit_in_bytes"] = "6442450944",
            ["/sys/fs/cgroup/memory/helper/memory.usage_in_bytes"] = "304942616",
            ["/sys/fs/cgroup/memory/memory.limit_in_bytes"] = limit,
            ["/sys/fs/cgroup/memory/memory.usage_in_bytes"] = "304942616"
        };
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 304942616, 6442450944, 4),
            () => RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path)), new SamplerClock());
        var sample = sampler.Capture();
        Assert.Null(sample.HeadroomBytes);
        Assert.Equal(6442450944, sample.AvailableMemoryBytes);
        Assert.Equal(61513957376, sample.MemoryLoadBytes);
        Assert.Equal(67189301248, sample.MemoryThresholdBytes);
        Assert.Equal("os-current", sample.MemoryEvidence);
        Assert.True(sample.IsPressured);
    }

    [Theory]
    [InlineData("/docker/xyz", "/docker/xyz/helper", "/sys/fs/cgroup/memory.max")]
    [InlineData("/", "/helper", "/sys/fs/cgroup/helper/memory.max")]
    [InlineData("/", "/helper", "/sys/fs/cgroup/helper/memory.current")]
    [InlineData("/", "/services/helper", "/sys/fs/cgroup/services/memory.max")]
    [InlineData("/", "/services/helper", "/sys/fs/cgroup/services/memory.current")]
    public void MissingNamespacedMountRootOrNonRootInterfacesCannotUseArcToProveHeadroom(string mountRoot, string membership, string missing)
    {
        var files = ArcHeadroomFiles();
        files["/proc/self/cgroup"] = $"0::{membership}\n";
        files["/proc/self/mountinfo"] = $"24 1 0:22 {mountRoot} /sys/fs/cgroup rw - cgroup2 cgroup rw\n";
        if (membership == "/services/helper")
        {
            files["/sys/fs/cgroup/services/helper/memory.max"] = "6442450944";
            files["/sys/fs/cgroup/services/helper/memory.current"] = "304942616";
            files["/sys/fs/cgroup/services/memory.max"] = "6442450944";
            files["/sys/fs/cgroup/services/memory.current"] = "304942616";
        }

        files.Remove(missing);
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 304942616, 6442450944, 4),
            () => RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path)), new SamplerClock());
        var sample = sampler.Capture();
        Assert.Null(sample.HeadroomBytes);
        Assert.Equal(6442450944, sample.AvailableMemoryBytes);
        Assert.Equal(1073741824, sample.ZfsReclaimableBytes);
        Assert.True(sample.IsPressured);
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad")]
    [InlineData("0")]
    [InlineData("6442450944")]
    public void RealRootExemptionDoesNotHideMalformedLimitsOrMissingUsageForAnExplicitFiniteLimit(string limit)
    {
        var files = ArcHeadroomFiles();
        files["/sys/fs/cgroup/memory.max"] = limit;
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 304942616, 6442450944, 4),
            () => RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path)), new SamplerClock());
        var sample = sampler.Capture();
        Assert.Null(sample.HeadroomBytes);
        Assert.True(sample.IsPressured);
    }

    [Theory]
    [InlineData("304942616", 304942616L, 6442450944L, false)]
    [InlineData("6400000000", 304942616L, 6442450944L, true)]
    [InlineData("304942616", 4510000000L, 6442450944L, true)]
    [InlineData(null, 304942616L, 6442450944L, true)]
    [InlineData("304942616", 304942616L, 3221225472L, true)]
    public void VerifiedArcEvictionRelievesOnlyHostPressureAndCannotHideContainerHeapOrUnknownLimits(string? charge, long heap, long allowance, bool pressured)
    {
        var files = ArcHeadroomFiles();
        if (charge is null) files.Remove("/sys/fs/cgroup/helper/memory.current");
        else files["/sys/fs/cgroup/helper/memory.current"] = charge;
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, heap, allowance, 4), () => RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path)), new SamplerClock());
        var sample = sampler.Capture();
        Assert.Equal(pressured, sample.IsPressured);
        Assert.Equal(1073741824, sample.ZfsReclaimableBytes);
        Assert.Equal(67122192384, sample.MemoryLoadBytes);
        Assert.Equal(67189301248, sample.MemoryThresholdBytes);
        Assert.Equal("os-current", sample.MemoryEvidence);
        if (!pressured) Assert.Equal(1073741824, sample.HeadroomBytes);
    }

    [Fact]
    public void SelectedContainerDiagnosticsRetainArcEvidenceWithoutReceivingItsCredit()
    {
        var files = ArcHeadroomFiles();
        files["/proc/meminfo"] = "MemTotal: 65614552 kB\nMemAvailable: 5542328 kB\n";
        files["/sys/fs/cgroup/helper/memory.current"] = "6400000000";
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 1, 6442450944, 4), () => RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path)), new SamplerClock());
        var sample = sampler.Capture();
        Assert.Equal("os-container-current", sample.MemoryEvidence);
        Assert.Equal(1073741824, sample.ZfsReclaimableBytes);
        Assert.Equal(42450944, sample.HeadroomBytes);
        Assert.Equal(6400000000, sample.MemoryLoadBytes);
        Assert.True(sample.IsPressured);
    }

    [Theory]
    [InlineData(2147483648L, 1073741824L, 314572800L, 314572800L)]
    [InlineData(2147483648L, 1879048192L, 1073741824L, 268435456L)]
    [InlineData(2147483648L, 2147483648L, 1073741824L, 0L)]
    [InlineData(2147483648L, 3221225472L, 1073741824L, 0L)]
    [InlineData(2147483648L, 0L, 0L, 0L)]
    public void ArcCreditNeverAddsOverlappingAvailabilityOrCreditsPinnedSizeOrTheMinimumFloor(long size, long minimum, long evictable, long credit)
    {
        var files = ArcHeadroomFiles();
        files["/proc/meminfo"] = "MemTotal: 65614552 kB\nMemAvailable: 307200 kB\n";
        files["/proc/spl/kstat/zfs/arcstats"] = ArcStatistics(size, minimum, evictable, 0, 0, 0);
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 1, 6442450944, 4), () => RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path)), new SamplerClock());
        var sample = sampler.Capture();
        Assert.Equal(credit, sample.ZfsReclaimableBytes);
        Assert.Equal(314572800, sample.HeadroomBytes);
        Assert.False(sample.HasHeadroomReserve);
        Assert.True(sample.IsPressured);
    }

    [Theory]
    [InlineData("size")]
    [InlineData("c_min")]
    [InlineData("mru_evictable_data")]
    [InlineData("mru_evictable_metadata")]
    [InlineData("mfu_evictable_data")]
    [InlineData("mfu_evictable_metadata")]
    public void EveryRequiredArcCounterMustBePresentUniqueAndWellFormed(string counter)
    {
        var original = ArcStatistics();
        var line = original.Split('\n').Single(value => value.StartsWith(counter + " ", StringComparison.Ordinal));
        foreach (var statistics in new[] { original.Replace(line + "\n", string.Empty, StringComparison.Ordinal), original + line + "\n", original.Replace(line, counter, StringComparison.Ordinal) })
        {
            AssertNoArcCredit(statistics);
        }
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("size 4 2147483648", "size 3 2147483648")]
    [InlineData("size 4 2147483648", "size 4 -1")]
    [InlineData("size 4 2147483648", "size 4 9223372036854775808")]
    [InlineData("size 4 2147483648", "size 4 67189301249")]
    [InlineData("c_min 4 1073741824", "c_min 4 67189301249")]
    [InlineData("mru_evictable_data 4 268435456", "mru_evictable_data 4 2147483648")]
    [InlineData("mru_evictable_data 4 268435456", "mru_evictable_data 4 9223372036854775807")]
    [InlineData("mru_evictable_data 4 268435456", "mru_evictable_data 4 +268435456")]
    [InlineData("mru_evictable_data 4 268435456", "mru_evictable_data 4 268435456 extra")]
    [InlineData("mru_evictable_data 4 268435456", "mru_evictable_data 4 invalid")]
    public void UnavailableMalformedOverflowingOrInconsistentArcStatisticsNeverManufactureHeadroom(string? find, string? replacement)
        => AssertNoArcCredit(replacement is null ? find : ArcStatistics().Replace(find!, replacement, StringComparison.Ordinal));

    [Theory]
    [InlineData("/proc/self/cgroup")]
    [InlineData("/proc/self/mountinfo")]
    [InlineData("/sys/fs/cgroup/helper/memory.max")]
    public void VerifiedArcCannotBypassAnUnobservedContainerHierarchy(string missing)
    {
        var files = ArcHeadroomFiles();
        files.Remove(missing);
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 1, 6442450944, 4), () => RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path)), new SamplerClock());
        var sample = sampler.Capture();
        Assert.Equal(1073741824, sample.ZfsReclaimableBytes);
        Assert.Null(sample.HeadroomBytes);
        Assert.True(sample.IsPressured);
    }

    [Fact]
    public void VerifiedHostArcCannotCreditANearlyFullAncestorWithAHealthyLeaf()
    {
        var files = ArcHeadroomFiles();
        files["/proc/self/cgroup"] = "0::/services/helper\n";
        files["/sys/fs/cgroup/services/helper/memory.max"] = "6442450944";
        files["/sys/fs/cgroup/services/helper/memory.current"] = "304942616";
        files["/sys/fs/cgroup/services/memory.max"] = "2147483648";
        files["/sys/fs/cgroup/services/memory.current"] = "2047483648";
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 1, 6442450944, 4), () => RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path)), new SamplerClock());
        var sample = sampler.Capture();
        Assert.Equal("os-current", sample.MemoryEvidence);
        Assert.Equal(1073741824, sample.ZfsReclaimableBytes);
        Assert.Equal(100000000, sample.HeadroomBytes);
        Assert.False(sample.HasHeadroomReserve);
        Assert.True(sample.IsPressured);
    }

    [Fact]
    public void ArcEvidenceUsesTheExistingBoundedOsReuseAndFreshAdmissionRules()
    {
        var files = ArcHeadroomFiles();
        var clock = new SamplerClock();
        var probes = 0;
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 1, 6442450944, 4), () => { probes++; return RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path)); }, clock);
        Assert.False(sampler.Capture().IsPressured);
        files.Remove("/proc/spl/kstat/zfs/arcstats");
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var reused = sampler.CaptureBeforeCatalogRead();
        Assert.False(reused.IsPressured);
        Assert.Equal(1073741824, reused.ZfsReclaimableBytes);
        Assert.Equal("os-recent", reused.MemoryEvidence);
        Assert.Equal(1, probes);
        var fresh = sampler.Capture();
        Assert.True(fresh.IsPressured);
        Assert.Null(fresh.ZfsReclaimableBytes);
        Assert.Equal(2, probes);
        files["/proc/spl/kstat/zfs/arcstats"] = ArcStatistics();
        Assert.False(sampler.Capture().IsPressured);
        files.Remove("/proc/spl/kstat/zfs/arcstats");
        clock.Advance(RuntimeResourceSampler.PreReadObservationLifetime + TimeSpan.FromTicks(1));
        var expired = sampler.CaptureBeforeCatalogRead();
        Assert.True(expired.IsPressured);
        Assert.Null(expired.ZfsReclaimableBytes);
        Assert.Equal("os-current", expired.MemoryEvidence);
        Assert.Equal(4, probes);
    }

    private static void AssertNoArcCredit(string? statistics)
    {
        var files = ArcHeadroomFiles();
        if (statistics is null) files.Remove("/proc/spl/kstat/zfs/arcstats");
        else files["/proc/spl/kstat/zfs/arcstats"] = statistics;
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 1, 6442450944, 4), () => RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path)), new SamplerClock());
        var sample = sampler.Capture();
        Assert.Null(sample.ZfsReclaimableBytes);
        Assert.Equal(67108864, sample.HeadroomBytes);
        Assert.True(sample.IsPressured);
    }

    private static Dictionary<string, string> ArcHeadroomFiles()
    {
        var files = HeadroomFiles();
        files["/proc/meminfo"] = "MemTotal: 65614552 kB\nMemAvailable: 65536 kB\n";
        files["/proc/spl/kstat/zfs/arcstats"] = ArcStatistics();
        return files;
    }

    private static string ArcStatistics(long size = 2147483648, long minimum = 1073741824, long mruData = 268435456, long mruMetadata = 268435456, long mfuData = 268435456, long mfuMetadata = 268435456)
        => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"13 1 0x01 100 10000 1 1\nname type data\nsize 4 {size}\nc_min 4 {minimum}\nmru_evictable_data 4 {mruData}\nmru_evictable_metadata 4 {mruMetadata}\nmfu_evictable_data 4 {mfuData}\nmfu_evictable_metadata 4 {mfuMetadata}\nmemory_available_bytes 3 -100\n");

    [Theory]
    [InlineData("304942616", 304942616L, 6442450944L, false)]
    [InlineData("6200000000", 304942616L, 6442450944L, true)]
    [InlineData("304942616", 4510000000L, 6442450944L, true)]
    [InlineData(null, 304942616L, 6442450944L, true)]
    [InlineData("bad", 304942616L, 6442450944L, true)]
    [InlineData("-1", 304942616L, 6442450944L, true)]
    [InlineData("6442450945", 304942616L, 6442450944L, true)]
    [InlineData("304942616", 304942616L, 3221225472L, true)]
    public void MeasuredHeadroomAdmitsTheReportedHostOnlyWhenEveryContainerAndHeapConstraintAllowsIt(string? charge, long heap, long managedAllowance, bool pressured)
    {
        var files = HeadroomFiles();
        if (charge is null) files.Remove("/sys/fs/cgroup/helper/memory.current");
        else files["/sys/fs/cgroup/helper/memory.current"] = charge;
        var sampler = new RuntimeResourceSampler(() => new(4, 61513957376, 67189301248, heap, managedAllowance, 4), () => RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path)), new SamplerClock());
        var sample = sampler.Capture();
        Assert.Equal(pressured, sample.IsPressured);
        Assert.Equal(Math.Min(6442450944, managedAllowance), sample.AvailableMemoryBytes);
        if (charge is null or "bad" or "-1" or "6442450945" || managedAllowance < 6442450944) Assert.Null(sample.HeadroomBytes);
        else Assert.NotNull(sample.HeadroomBytes);
        if (!pressured)
        {
            Assert.Equal(5675343872, sample.HeadroomBytes);
            Assert.Equal(61513957376, sample.MemoryLoadBytes);
            Assert.Equal(67189301248, sample.MemoryThresholdBytes);
            Assert.Equal("os-current", sample.MemoryEvidence);
            Assert.True(sample.MemoryLoadBytes >= sample.MemoryThresholdBytes * .90);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryAncestorRetainsItsAbsoluteReserveEvenWhenTheHostHasTheWorstFreeFraction(bool parent)
    {
        var files = HeadroomFiles();
        files["/sys/fs/cgroup/helper/memory.max"] = "1073741824";
        files["/sys/fs/cgroup/helper/memory.current"] = "973741824";
        if (parent)
        {
            files["/proc/self/cgroup"] = "0::/services/helper\n";
            files["/sys/fs/cgroup/services/helper/memory.max"] = "536870912";
            files["/sys/fs/cgroup/services/helper/memory.current"] = "100000000";
            files["/sys/fs/cgroup/services/memory.max"] = "1073741824";
            files["/sys/fs/cgroup/services/memory.current"] = "973741824";
        }

        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 1, 6442450944, 4), () => RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path)), new SamplerClock());
        var sample = sampler.Capture();
        Assert.Equal("os-current", sample.MemoryEvidence);
        Assert.Equal(100000000, sample.HeadroomBytes);
        Assert.True(sample.IsPressured);
    }

    [Theory]
    [InlineData("/sys/fs/cgroup/helper/memory.max")]
    [InlineData("/proc/self/cgroup")]
    [InlineData("/proc/self/mountinfo")]
    public void IncompleteHierarchyEvidenceCannotUseHostHeadroomToOverrideRelativePressure(string missing)
    {
        var files = HeadroomFiles();
        files.Remove(missing);
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 1, 6442450944, 4), () => RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path)), new SamplerClock());
        var sample = sampler.Capture();
        Assert.Null(sample.HeadroomBytes);
        Assert.True(sample.IsPressured);
    }

    private static Dictionary<string, string> HeadroomFiles() => new()
    {
        ["/proc/meminfo"] = "MemTotal: 65614552 kB\nMemAvailable: 5542328 kB\n",
        ["/proc/self/cgroup"] = "0::/helper\n",
        ["/proc/self/mountinfo"] = "24 1 0:22 / /sys/fs/cgroup rw - cgroup2 cgroup rw\n",
        ["/sys/fs/cgroup/helper/memory.max"] = "6442450944",
        ["/sys/fs/cgroup/helper/memory.current"] = "304942616"
    };

    [Theory]
    [InlineData("304942616", false)]
    [InlineData("6200000000", true)]
    [InlineData(null, true)]
    public void V1RequiresCompleteUsageCountersForEveryFiniteAncestor(string? charge, bool pressured)
    {
        var files = new Dictionary<string, string>
        {
            ["/proc/meminfo"] = "MemTotal: 65614552 kB\nMemAvailable: 5542328 kB\n",
            ["/proc/self/cgroup"] = "8:memory:/helper\n",
            ["/proc/self/mountinfo"] = "24 1 0:22 / /sys/fs/cgroup/memory rw - cgroup cgroup rw,memory\n",
            ["/sys/fs/cgroup/memory/helper/memory.limit_in_bytes"] = "6442450944",
            ["/sys/fs/cgroup/memory/memory.limit_in_bytes"] = "9223372036854771712",
            ["/sys/fs/cgroup/memory/memory.usage_in_bytes"] = "100000000"
        };
        if (charge is not null) files["/sys/fs/cgroup/memory/helper/memory.usage_in_bytes"] = charge;
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 304942616, 6442450944, 4), () => RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path)), new SamplerClock());
        Assert.Equal(pressured, sampler.Capture().IsPressured);
        files.Remove("/sys/fs/cgroup/memory/memory.usage_in_bytes");
        Assert.Null(sampler.Capture().HeadroomBytes);
        Assert.True(sampler.Capture().IsPressured);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(6442450944L)]
    public void HostOnlyCountersCannotProveHeadroomForAnUnknownOrSmallerManagedAllowance(long managedAllowance)
    {
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 304942616, managedAllowance, 4), () => new(67189301248, 5675343872), new SamplerClock());
        var sample = sampler.Capture();
        Assert.Null(sample.HeadroomBytes);
        Assert.True(sample.IsPressured);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreReadReuseKeepsHeapAllowanceProcessorsAndGcObservationsLive(bool container)
    {
        var clock = new SamplerClock();
        var managed = new RuntimeResourceSampler.ManagedSample(4, 0, 100, 1, 1000, 8);
        var free = 900L;
        var managedProbes = 0;
        var systemProbes = 0;
        var sampler = new RuntimeResourceSampler(
            () => { managedProbes++; return managed; },
            () => { systemProbes++; return new(1000, free) { ContainerPressure = container, AllowanceBytes = container ? 500 : 1000 }; }, clock);
        Assert.False(sampler.Capture().IsPressured);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        managed = new(5, 99, 100, 800, 1000, 2);
        var heapPressure = sampler.CaptureBeforeCatalogRead();
        Assert.True(heapPressure.IsPressured);
        Assert.Equal(800, heapPressure.HeapBytes);
        Assert.Equal(container ? 500 : 1000, heapPressure.AvailableMemoryBytes);
        Assert.Equal(2, heapPressure.ProcessorCount);
        Assert.Equal(container ? "os-container-recent" : "os-recent", heapPressure.MemoryEvidence);
        Assert.Equal(0, heapPressure.GcObservationAgeSeconds);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        managed = managed with { HeapBytes = 1, AvailableBytes = 200 };
        var smallerAllowance = sampler.CaptureBeforeCatalogRead();
        Assert.False(smallerAllowance.IsPressured);
        Assert.Equal(200, smallerAllowance.AvailableMemoryBytes);
        Assert.Equal(.05, smallerAllowance.GcObservationAgeSeconds);
        Assert.Equal(1, systemProbes);
        Assert.Equal(3, managedProbes);
        free = 10;
        var fresh = sampler.Capture();
        Assert.True(fresh.IsPressured);
        Assert.Equal(container ? "os-container-current" : "os-current", fresh.MemoryEvidence);
        Assert.Equal(2, systemProbes);
        Assert.Equal(4, managedProbes);
    }

    [Fact]
    public void PreReadReuseHasAMonotonicAgeThatRepeatedReadsAndUtcCorrectionsCannotRenew()
    {
        var clock = new SamplerClock();
        var systemProbes = 0;
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 1, 1000, 4), () => { systemProbes++; return new(1000, 900); }, clock);
        Assert.Equal("os-current", sampler.CaptureBeforeCatalogRead().MemoryEvidence);
        for (var read = 0; read < 100; read++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(1));
            Assert.Equal("os-recent", sampler.CaptureBeforeCatalogRead().MemoryEvidence);
        }

        clock.Advance(RuntimeResourceSampler.PreReadObservationLifetime - TimeSpan.FromMilliseconds(100));
        clock.CorrectUtc(TimeSpan.FromDays(-1));
        Assert.Equal("os-recent", sampler.CaptureBeforeCatalogRead().MemoryEvidence);
        Assert.Equal(1, systemProbes);
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.Equal("os-current", sampler.CaptureBeforeCatalogRead().MemoryEvidence);
        Assert.Equal(2, systemProbes);
    }

    [Fact]
    public void ASlowOsProbeCannotStartAFreshPreReadReuseWindowWhenItReturns()
    {
        var clock = new SamplerClock();
        var systemProbes = 0;
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 1, 1000, 4), () =>
        {
            if (++systemProbes == 1) clock.Advance(RuntimeResourceSampler.PreReadObservationLifetime + TimeSpan.FromTicks(1));
            return new(1000, 900);
        }, clock);
        Assert.False(sampler.Capture().IsPressured);
        Assert.Equal("os-current", sampler.CaptureBeforeCatalogRead().MemoryEvidence);
        Assert.Equal(2, systemProbes);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(0L, 0L)]
    [InlineData(1000L, -1L)]
    public void UnavailableOrMalformedOsEvidenceCannotReuseAnOlderHealthyPreReadSample(long? total, long? free)
    {
        RuntimeResourceSampler.SystemSample? system = new(1000, 900);
        var systemProbes = 0;
        var sampler = new RuntimeResourceSampler(() => new(4, 99, 100, 1, 1000, 4), () => { systemProbes++; return system; }, new SamplerClock());
        Assert.False(sampler.Capture().IsPressured);
        system = total.HasValue ? new(total.Value, free!.Value) : null;
        Assert.True(sampler.Capture().IsPressured);
        var preRead = sampler.CaptureBeforeCatalogRead();
        Assert.True(preRead.IsPressured);
        Assert.Equal("gc-bounded", preRead.MemoryEvidence);
        Assert.Equal(3, systemProbes);
    }

    [Fact]
    public void AThrowingFreshOsProbeInvalidatesOlderPreReadEvidenceWithoutSuppressingTheFailure()
    {
        var systemProbes = 0;
        var cause = new IOException("OS probe unavailable.");
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 1, 1000, 4), () =>
        {
            var probe = ++systemProbes;
            if (probe == 2) throw cause;
            return new(1000, probe == 1 ? 900 : 10);
        }, new SamplerClock());
        Assert.False(sampler.Capture().IsPressured);
        Assert.Same(cause, Assert.Throws<IOException>(() => sampler.Capture()));
        var preRead = sampler.CaptureBeforeCatalogRead();
        Assert.True(preRead.IsPressured);
        Assert.Equal("os-current", preRead.MemoryEvidence);
        Assert.Equal(3, systemProbes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOlderConcurrentOsCompletionCannotReplaceNewerPreReadEvidenceEvenAtTheSameTimestamp(bool newerAvailable)
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var systemProbes = 0;
        var sampler = new RuntimeResourceSampler(() => new(4, 99, 100, 1, 1000, 4), () =>
        {
            if (Interlocked.Increment(ref systemProbes) == 1)
            {
                started.Set();
                release.Wait(TestContext.Current.CancellationToken);
                return new(1000, 900);
            }

            return newerAvailable ? new(1000, 10) : null;
        }, new SamplerClock());
        var older = Task.Factory.StartNew(sampler.Capture, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.True(sampler.Capture().IsPressured);
            release.Set();
            Assert.False((await older.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).IsPressured);
            var preRead = sampler.CaptureBeforeCatalogRead();
            Assert.True(preRead.IsPressured);
            Assert.Equal(newerAvailable ? "os-recent" : "gc-bounded", preRead.MemoryEvidence);
            Assert.Equal(newerAvailable ? 2 : 3, Volatile.Read(ref systemProbes));
        }
        finally
        {
            release.Set();
            await older.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public void APreReadProbeCannotReuseAnOsObservationFromAFutureMonotonicTimestamp()
    {
        var clock = new SamplerClock();
        var systemProbes = 0;
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 1, 1000, 4), () => { systemProbes++; return new(1000, 900); }, clock);
        Assert.False(sampler.Capture().IsPressured);
        clock.Advance(TimeSpan.FromTicks(-1));
        Assert.Equal("os-current", sampler.CaptureBeforeCatalogRead().MemoryEvidence);
        Assert.Equal(2, systemProbes);
    }

    [Fact]
    public async Task AnOlderConcurrentGcSampleCannotReplaceANewerHealthyObservationOrUseItsSupersededLoad()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var calls = 0;
        var sampler = new RuntimeResourceSampler(() =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                started.Set();
                release.Wait(TestContext.Current.CancellationToken);
                return new(4, 99, 100, 1, 1000, 4);
            }

            return new(5, 1, 100, 1, 1000, 4);
        }, () => null, TimeProvider.System);
        var older = Task.Factory.StartNew(sampler.Capture, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.False(sampler.Capture().IsPressured);
            release.Set();
            Assert.False((await older.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).IsPressured);
        }
        finally
        {
            release.Set();
            await older.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task ANewerCollectionObservedDuringAnotherCapturesOsProbeSupersedesItsOlderGcFallback()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var managedCalls = 0;
        var systemCalls = 0;
        var sampler = new RuntimeResourceSampler(
            () => Interlocked.Increment(ref managedCalls) == 1 ? new(4, 99, 100, 1, 1000, 4) : new(5, 1, 100, 1, 1000, 4),
            () =>
            {
                if (Interlocked.Increment(ref systemCalls) == 1)
                {
                    started.Set();
                    release.Wait(TestContext.Current.CancellationToken);
                }

                return null;
            }, TimeProvider.System);
        var older = Task.Factory.StartNew(sampler.Capture, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.False(sampler.Capture().IsPressured);
            release.Set();
            Assert.False((await older.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).IsPressured);
        }
        finally
        {
            release.Set();
            await older.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public void ASlowUnavailableOsProbeCannotExtendTheGcFallbackPastItsOriginalObservationWindow()
    {
        var clock = new SamplerClock();
        var sampler = new RuntimeResourceSampler(() => new(4, 99, 100, 1, 1000, 4), () => { clock.Advance(TimeSpan.FromSeconds(40)); return null; }, clock);
        var sample = sampler.Capture();
        Assert.False(sample.IsPressured);
        Assert.Equal("heap-current", sample.MemoryEvidence);
        Assert.Equal(40, sample.GcObservationAgeSeconds);
    }

    [Fact]
    public void EqualGcIndicesKeepTheEarliestObservationWhenTheLaterOsProbePublishesFirst()
    {
        var clock = new SamplerClock();
        var nested = false;
        var index = 4L;
        ResourceUsage? later = null;
        RuntimeResourceSampler? sampler = null;
        sampler = new RuntimeResourceSampler(() => new(index, 99, 100, 1, 1000, 4), () =>
        {
            if (!nested)
            {
                nested = true;
                clock.Advance(TimeSpan.FromSeconds(25));
                later = sampler!.Capture();
                clock.Advance(TimeSpan.FromSeconds(15));
            }

            return null;
        }, clock);
        var first = sampler.Capture();
        Assert.NotNull(later);
        Assert.True(later.IsPressured);
        Assert.Equal(0, later.GcObservationAgeSeconds);
        Assert.False(first.IsPressured);
        Assert.Equal("heap-current", first.MemoryEvidence);
        Assert.Equal(40, first.GcObservationAgeSeconds);
        Assert.False(sampler.Capture().IsPressured);
        index++;
        Assert.True(sampler.Capture().IsPressured);
        Assert.Equal(0, sampler.Capture().GcObservationAgeSeconds);
    }

    [Fact]
    public void AWallClockCorrectionIntoAnOldGcWindowCannotReviveItsExpiredPressure()
    {
        var clock = new SamplerClock();
        var sampler = new RuntimeResourceSampler(() => new(4, 99, 100, 1, 1000, 4), () => null, clock);
        Assert.True(sampler.Capture().IsPressured);
        clock.Advance(TimeSpan.FromSeconds(40));
        Assert.False(sampler.Capture().IsPressured);
        clock.CorrectUtc(TimeSpan.FromSeconds(-30));
        Assert.False(sampler.Capture().IsPressured);
        Assert.True(sampler.Capture().GcObservationAgeSeconds > 30);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CleanInactiveFileCacheIsReclaimableButTheHardCgroupAllowanceAndNonReclaimablePressureRemain(bool unified)
    {
        var root = unified ? "/sys/fs/cgroup" : "/sys/fs/cgroup/memory";
        var files = new Dictionary<string, string>
        {
            ["/proc/meminfo"] = "MemTotal: 8388608 kB\nMemAvailable: 6291456 kB\n",
            [root + (unified ? "/memory.max" : "/memory.limit_in_bytes")] = "2147483648",
            [root + (unified ? "/memory.current" : "/memory.usage_in_bytes")] = "2040109465",
            [root + "/memory.stat"] = unified ? "inactive_file 1288490188\nfile_dirty 0\nfile_writeback 0\n" : "total_inactive_file 1288490188\ntotal_dirty 0\ntotal_writeback 0\n"
        };
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 0, 1024, 8589934592, 4), () => RuntimeResourceSampler.CaptureLinuxMemory(path => files.GetValueOrDefault(path)), TimeProvider.System);
        Assert.False(sampler.Capture().IsPressured);
        Assert.Equal(2147483648, sampler.Capture().AvailableMemoryBytes);
        files[root + "/memory.stat"] = unified ? "inactive_file 1288490188\nfile_dirty 1288490188\nfile_writeback 0\n" : "total_inactive_file 1288490188\ntotal_dirty 1288490188\ntotal_writeback 0\n";
        Assert.True(sampler.Capture().IsPressured);
        files[root + "/memory.stat"] = unified ? "inactive_file 0\n" : "total_inactive_file 0\n";
        Assert.True(sampler.Capture().IsPressured);
    }

    [Theory]
    [InlineData("inactive_file 1200\nfile_dirty 0\nfile_writeback 0\n", 1300)]
    [InlineData("inactive_file 1200\nfile_dirty 100\nfile_writeback 200\n", 1000)]
    [InlineData("inactive_file 1200\nfile_dirty 1200\nfile_writeback 0\n", 100)]
    [InlineData("inactive_file 1200\nfile_dirty 0\nfile_writeback 1200\n", 100)]
    [InlineData("inactive_file 1200\nfile_dirty 9223372036854775807\nfile_writeback 9223372036854775807\n", 100)]
    [InlineData(null, 100)]
    [InlineData("file_dirty 0\nfile_writeback 0\n", 100)]
    [InlineData("inactive_file 1200\nfile_writeback 0\n", 100)]
    [InlineData("inactive_file 1200\nfile_dirty 0\n", 100)]
    [InlineData("inactive_file -1\nfile_dirty 0\nfile_writeback 0\n", 100)]
    [InlineData("inactive_file 1901\nfile_dirty 0\nfile_writeback 0\n", 100)]
    [InlineData("inactive_file 9223372036854775808\nfile_dirty 0\nfile_writeback 0\n", 100)]
    [InlineData("inactive_file 1200\ninactive_file 1200\nfile_dirty 0\nfile_writeback 0\n", 100)]
    [InlineData("inactive_file 1200\ninactive_file\nfile_dirty 0\nfile_writeback 0\n", 100)]
    [InlineData("inactive_file 1200\nfile_dirty -1\nfile_writeback 0\n", 100)]
    [InlineData("inactive_file 1200\nfile_dirty bad\nfile_writeback 0\n", 100)]
    [InlineData("inactive_file 1200\nfile_dirty 0\nfile_dirty 0\nfile_writeback 0\n", 100)]
    [InlineData("inactive_file 1200\nfile_dirty 0\nfile_writeback -1\n", 100)]
    [InlineData("inactive_file 1200\nfile_dirty 0\nfile_writeback bad\n", 100)]
    [InlineData("inactive_file 1200\nfile_dirty 0\nfile_writeback 0\nfile_writeback 0\n", 100)]
    [InlineData("unrelated 123\ninactive_file\ninactive_file_extra 1200\nfile_dirty 0\nfile_writeback 0\n", 100)]
    [InlineData("inactive_file\t1200\nfile_dirty\t0\nfile_writeback\t0\n", 1300)]
    public void CgroupCacheReclamationRequiresCompleteValidCountersAndNeverSubtractsDirtyOrWritebackCharges(string? statistics, long expectedFree)
    {
        var sample = RuntimeResourceSampler.ParseLinuxMemory("MemTotal: 8000 kB\nMemAvailable: 7200 kB\n", "2000", "1900", statistics);
        var captured = Assert.IsType<RuntimeResourceSampler.SystemSample>(sample);
        Assert.Equal(2000, captured.TotalBytes);
        Assert.Equal(expectedFree, captured.AvailableBytes);
        Assert.Equal(2000, captured.AllowanceBytes);
    }

    [Theory]
    [InlineData("total_inactive_file 1200\ntotal_dirty 100\ntotal_writeback 200\ninactive_file 1800\ndirty 0\nwriteback 0\n", 1000)]
    [InlineData("inactive_file 1200\ndirty 100\nwriteback 200\n", 1000)]
    [InlineData("total_inactive_file 1800\ntotal_writeback 0\ndirty 0\nwriteback 0\n", 100)]
    [InlineData("total_inactive_file 1800\ntotal_dirty 0\ndirty 0\nwriteback 0\n", 100)]
    [InlineData("total_inactive_file -1\ninactive_file 1800\ntotal_dirty 0\ntotal_writeback 0\n", 100)]
    [InlineData("total_inactive_file 1800\ntotal_dirty bad\ndirty 0\ntotal_writeback 0\n", 100)]
    [InlineData("total_inactive_file 1800\ntotal_dirty 0\ntotal_dirty 0\ndirty 0\ntotal_writeback 0\n", 100)]
    public void CgroupV1HierarchicalCacheCountersCannotBeCombinedWithOnlyLocalDirtyEvidence(string statistics, long expectedFree)
    {
        var sample = RuntimeResourceSampler.ParseLinuxMemory("MemTotal: 8000 kB\nMemAvailable: 7200 kB\n", "2000", "1900", statistics, unified: false);
        var captured = Assert.IsType<RuntimeResourceSampler.SystemSample>(sample);
        Assert.Equal(expectedFree, captured.AvailableBytes);
        Assert.Equal(2000, captured.AllowanceBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SupersededGcLoadDoesNotHideTheSameCapturesLiveHeapOrOsPressure(bool osPressure)
    {
        var clock = new SamplerClock();
        var sample = new RuntimeResourceSampler.ManagedSample(5, 1, 100, 1, 1000, 4);
        RuntimeResourceSampler.SystemSample? system = null;
        var sampler = new RuntimeResourceSampler(() => sample, () => system, clock);
        Assert.False(sampler.Capture().IsPressured);
        clock.Advance(TimeSpan.FromSeconds(10));
        sample = new(4, 99, 100, osPressure ? 1 : 800, 1000, 4);
        if (osPressure) system = new(1000, 10);
        var capture = sampler.Capture();
        Assert.True(capture.IsPressured);
        Assert.Equal(osPressure ? "os-current" : "heap-current", capture.MemoryEvidence);
        Assert.Equal(osPressure ? 990 : 0, capture.MemoryLoadBytes);
        Assert.Equal(10, capture.GcObservationAgeSeconds);
        sample = new(5, 1, 100, 1, 1000, 4);
        system = null;
        Assert.False(sampler.Capture().IsPressured);
        Assert.Equal(10, sampler.Capture().GcObservationAgeSeconds);
    }

    private sealed class SamplerClock : TimeProvider
    {
        private DateTimeOffset _utc = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public override DateTimeOffset GetUtcNow() => _utc;

        internal void Advance(TimeSpan elapsed) { _timestamp += elapsed.Ticks; _utc += elapsed; }
        internal void CorrectUtc(TimeSpan correction) => _utc += correction;
    }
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
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 1024000, 1, 1024000, 8), () => system, TimeProvider.System);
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
        var captured = Assert.IsType<RuntimeResourceSampler.SystemSample>(system);
        Assert.Equal(200000, captured.TotalBytes);
        Assert.Equal(10000, captured.AvailableBytes);
        Assert.Equal(100000, captured.AllowanceBytes);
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
        var captured = Assert.IsType<RuntimeResourceSampler.SystemSample>(system);
        Assert.Equal(100000, captured.TotalBytes);
        Assert.Equal(1000, captured.AvailableBytes);
        Assert.Null(captured.HeadroomBytes);
    }

    [Theory]
    [InlineData("0::/../../foreign\n", "24 1 0:22 / /sys/fs/cgroup rw - cgroup2 cgroup rw\n")]
    [InlineData("0::/other/helper\n", "24 1 0:22 /services /sys/fs/cgroup rw - cgroup2 cgroup rw\n")]
    [InlineData("invalid", "invalid")]
    [InlineData("0::/helper\n", "24 1 0:22 / ../../foreign rw - cgroup2 cgroup rw\n")]
    [InlineData("0::/helper\n", "24 1 0:22 relative /sys/fs/cgroup rw - cgroup2 cgroup rw\n")]
    [InlineData("0::/helper\n", "24 1 0:22 /../foreign /sys/fs/cgroup rw - cgroup2 cgroup rw\n")]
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
        var captured = Assert.IsType<RuntimeResourceSampler.SystemSample>(system);
        Assert.Equal(1024000, captured.TotalBytes);
        Assert.Equal(1024000, captured.AllowanceBytes);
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
        var captured = Assert.IsType<RuntimeResourceSampler.SystemSample>(system);
        Assert.Equal(100000, captured.TotalBytes);
        Assert.Equal(5000, captured.AvailableBytes);
        Assert.Null(captured.HeadroomBytes);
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
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 1024000, 1, 1024000, 8), () => system, TimeProvider.System);
        var usage = sampler.Capture();
        Assert.True(usage.IsPressured);
        Assert.Equal(100000, usage.AvailableMemoryBytes);
    }

    [Fact]
    public void MissingContainerUsageDoesNotRemoveItsKnownHeapAllowance()
    {
        var system = RuntimeResourceSampler.ParseLinuxMemory("MemTotal: 1000 kB\nMemAvailable: 900 kB\n", "100000", null);
        var sampler = new RuntimeResourceSampler(() => new(4, 0, 1024000, 80000, 1024000, 8), () => system, TimeProvider.System);
        Assert.Equal(100000, sampler.Capture().AvailableMemoryBytes);
        Assert.True(sampler.Capture().IsPressured);
    }

    [Fact]
    public void CurrentOsPressureUsesItsOwnDomainInsteadOfAnUnrelatedGcThreshold()
    {
        var sampler = new RuntimeResourceSampler(() => new(4, 99, 100, 1, 1000, 8), () => new(1000, 900), TimeProvider.System);
        Assert.False(sampler.Capture().IsPressured);
        Assert.Equal(1000, sampler.Capture().MemoryThresholdBytes);
    }

    [Fact]
    public void AnUnchangedOldGcObservationCannotRejectARecoveredCurrentHeapForever()
    {
        var clock = new SamplerClock();
        var sampler = new RuntimeResourceSampler(() => new(4, 99, 100, 1, 1000, 8), () => null, clock);
        Assert.True(sampler.Capture().IsPressured);
        clock.Advance(RuntimeResourceSampler.GcObservationLifetime + TimeSpan.FromSeconds(1));
        var recovered = sampler.Capture();
        Assert.False(recovered.IsPressured);
        Assert.Equal("heap-current", recovered.MemoryEvidence);
        Assert.Equal(1, recovered.HeapBytes);
    }

    [Fact]
    public void CurrentOsPressureStillRejectsWorkAndRecoveryIsVisibleWithoutAnotherCollection()
    {
        var clock = new SamplerClock();
        var free = 1L;
        var sampler = new RuntimeResourceSampler(() => new(4, 99, 100, 1, 100, 8), () => new(100, free), clock);
        clock.Advance(TimeSpan.FromMinutes(10));
        var resources = new ResourceBudget(sampler.Capture);
        Assert.Throws<RuntimeMemoryPressureException>(() => resources.RequireCapacity());
        free = 99;
        resources.RequireCapacity();
        Assert.Equal("os-current", resources.Capture().MemoryEvidence);
        Assert.Equal(1, resources.Deferrals);
    }

    [Fact]
    public void CurrentHeapPressureRemainsActiveAfterTheGcSystemSampleExpires()
    {
        var clock = new SamplerClock();
        var sampler = new RuntimeResourceSampler(() => new(4, 99, 100, 800, 1000, 1), () => null, clock);
        sampler.Capture();
        clock.Advance(TimeSpan.FromMinutes(1));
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
        var captured = Assert.IsType<RuntimeResourceSampler.SystemSample>(sample);
        Assert.Equal(expectedTotal, captured.TotalBytes);
        Assert.Equal(expectedFree, captured.AvailableBytes);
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
        var sampler = new RuntimeResourceSampler(() => new(0, 0, 0, 1, 0, 4), () => new(1000, 900), TimeProvider.System);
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
        var captured = Assert.IsType<RuntimeResourceSampler.SystemSample>(sample);
        Assert.Equal(1024000, captured.TotalBytes);
        Assert.Equal(921600, captured.AvailableBytes);
    }

    [Fact]
    public void ANewCollectionRenewsGcFallbackWhileUtcCorrectionCannotChangeItsElapsedAge()
    {
        var clock = new SamplerClock();
        var index = 4L;
        var sampler = new RuntimeResourceSampler(() => new(index, 99, 100, 1, 1000, 8), () => null, clock);
        Assert.True(sampler.Capture().IsPressured);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(sampler.Capture().IsPressured);
        index++;
        Assert.True(sampler.Capture().IsPressured);
        clock.CorrectUtc(TimeSpan.FromMinutes(-1));
        Assert.True(sampler.Capture().IsPressured);
        clock.Advance(TimeSpan.FromSeconds(31));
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
