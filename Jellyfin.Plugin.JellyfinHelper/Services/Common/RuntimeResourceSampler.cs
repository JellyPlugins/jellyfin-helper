using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Common;

/// <summary>Fresh admission/post-read OS pressure, short pre-read OS reuse and a bounded GC fallback; never forces a collection.</summary>
internal sealed partial class RuntimeResourceSampler
{
    internal static readonly TimeSpan GcObservationLifetime = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan PreReadObservationLifetime = TimeSpan.FromMilliseconds(250);
    private static readonly string[] ArcEvictableCounters = ["mru_evictable_data", "mru_evictable_metadata", "mfu_evictable_data", "mfu_evictable_metadata"];
    private readonly Func<ManagedSample> _managed;
    private readonly Func<SystemSample?> _system;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private long _gcIndex = long.MinValue;
    private long _gcObservedAt;
    private long _systemProbeOrder;
    private SystemObservation? _recentSystem;

    internal RuntimeResourceSampler()
        : this(CaptureManaged, CaptureSystem, TimeProvider.System)
    {
    }

    internal RuntimeResourceSampler(Func<ManagedSample> managed, Func<SystemSample?> system, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(managed);
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(clock);
        _managed = managed;
        _system = system;
        _clock = clock;
    }

    internal ResourceUsage Capture() => Capture(reuseRecentSystem: false);

    // Only OS evidence may be reused here. Admission and every completed read
    // use Capture(), while managed heap and GC evidence are sampled on both paths.
    internal ResourceUsage CaptureBeforeCatalogRead() => Capture(reuseRecentSystem: true);

    private ResourceUsage Capture(bool reuseRecentSystem)
    {
        var managed = _managed();
        var observedAt = _clock.GetTimestamp();
        var (system, reusedSystem) = ObserveSystem(observedAt, reuseRecentSystem);
        TimeSpan gcAge;
        bool currentGc;
        lock (_gate)
        {
            if (managed.GcIndex > _gcIndex)
            {
                _gcIndex = managed.GcIndex;
                _gcObservedAt = observedAt;
            }
            else if (managed.GcIndex == _gcIndex && observedAt < _gcObservedAt)
            {
                // Equal-index probes can finish out of order; a later arrival
                // must not renew the window that began at the earliest observation.
                _gcObservedAt = observedAt;
            }

            currentGc = managed.GcIndex == _gcIndex;
            gcAge = _clock.GetElapsedTime(_gcObservedAt);
        }

        // An OS probe can wait while another capture sees a newer collection.
        // Admit GC indices and calculate age only after every external probe returns.
        if (system is { TotalBytes: > 0, AvailableBytes: >= 0 } currentSystem)
        {
            var allowance = managed.AvailableBytes > 0 ? Math.Min(managed.AvailableBytes, currentSystem.AllowanceBytes) : currentSystem.AllowanceBytes;
            var evidence = (currentSystem.ContainerPressure, reusedSystem) switch
            {
                (true, true) => "os-container-recent",
                (true, false) => "os-container-current",
                (false, true) => "os-recent",
                _ => "os-current"
            };

            return new(currentSystem.TotalBytes - Math.Min(currentSystem.AvailableBytes, currentSystem.TotalBytes), currentSystem.TotalBytes, managed.HeapBytes, allowance, managed.Processors)
            {
                MemoryEvidence = evidence, GcObservationAgeSeconds = Math.Max(0, gcAge.TotalSeconds),
                // A smaller GC allowance may hide a hard limit not covered by the OS counters.
                HeadroomBytes = managed.AvailableBytes <= 0 || managed.AvailableBytes < currentSystem.AllowanceBytes ? null : currentSystem.HeadroomBytes,
                HasHeadroomReserve = currentSystem.HasHeadroomReserve, ZfsReclaimableBytes = currentSystem.ZfsReclaimableBytes
            };
        }

        var gcUsable = currentGc && gcAge >= TimeSpan.Zero && gcAge <= GcObservationLifetime;
        // A stale high system-load sample must not permanently block a low current
        // heap when no fresh OS observation is available. Heap admission remains live.
        return new(gcUsable ? managed.LoadBytes : 0, gcUsable ? managed.ThresholdBytes : 0, managed.HeapBytes, managed.AvailableBytes, managed.Processors)
        {
            MemoryEvidence = gcUsable ? "gc-bounded" : "heap-current", GcObservationAgeSeconds = Math.Max(0, gcAge.TotalSeconds)
        };
    }

    private (SystemSample? Sample, bool Reused) ObserveSystem(long observedAt, bool reuseRecentSystem)
    {
        if (reuseRecentSystem)
        {
            lock (_gate)
            {
                if (_recentSystem is { } observation && observation.Sample is { TotalBytes: > 0, AvailableBytes: >= 0 } recent)
                {
                    var age = _clock.GetElapsedTime(observation.ObservedAt);
                    if (age >= TimeSpan.Zero && age <= PreReadObservationLifetime)
                    {
                        return (recent, true);
                    }
                }
            }
        }

        var order = Interlocked.Increment(ref _systemProbeOrder);
        SystemSample? sample = null;
        try
        {
            sample = _system();
        }
        finally
        {
            lock (_gate)
            {
                // The probe's start bounds its age, including slow file I/O.
                // An older completion cannot replace newer or failed evidence.
                if (_recentSystem is null || order > _recentSystem.Value.ProbeOrder)
                {
                    _recentSystem = new(sample, observedAt, order);
                }
            }
        }

        return (sample, false);
    }

    private static ManagedSample CaptureManaged()
    {
        var memory = GC.GetGCMemoryInfo();
        return new(memory.Index, memory.MemoryLoadBytes, memory.HighMemoryLoadThresholdBytes, GC.GetTotalMemory(forceFullCollection: false), memory.TotalAvailableMemoryBytes, Environment.ProcessorCount);
    }

    private static SystemSample? CaptureSystem()
    {
        if (OperatingSystem.IsWindows())
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            return ReadMemoryStatus(ref status) && status.TotalPhysical <= long.MaxValue && status.AvailablePhysical <= long.MaxValue
                ? new((long)status.TotalPhysical, (long)status.AvailablePhysical)
                : null;
        }

        if (OperatingSystem.IsLinux())
        {
            return CaptureLinuxMemory(path => ReadEvidence(path));
        }

        return null;
    }

    // Dictionary-backed fixtures use null for confirmed absence, not read failures.
    internal static SystemSample? CaptureLinuxMemory(Func<string, string?> read)
        => CaptureLinuxMemory(path =>
        {
            var content = read(path);
            return (content, content is null);
        });

    internal static SystemSample? CaptureLinuxMemory(Func<string, (string? Content, bool ConfirmedAbsent)> read)
    {
        var host = ParseLinuxMemory(read("/proc/meminfo").Content, "max", null);
        if (host is null)
        {
            return null;
        }

        var current = ApplyZfsMemory(host.Value, read("/proc/spl/kstat/zfs/arcstats").Content);
        var memberships = read("/proc/self/cgroup").Content;
        var mounts = read("/proc/self/mountinfo").Content;
        var groups = (memberships ?? string.Empty).Split('\n').Select(MemoryMembership).OfType<CgroupMembership>().ToArray();
        var knownHierarchy = groups.Length > 0 && groups.All(group => group.Path.Length > 0
            && (mounts ?? string.Empty).Split('\n').Any(mount => ResolveCgroupMount(group, mount) is { HierarchyRoot: true }));
        var directories = CgroupDirectories(memberships, mounts);
        foreach (var directory in directories.Distinct())
        {
            var limit = read(directory.Path + (directory.Unified ? "/memory.max" : "/memory.limit_in_bytes"));
            var usage = read(directory.Path + (directory.Unified ? "/memory.current" : "/memory.usage_in_bytes")).Content;
            // Only confirmed absence identifies a real v2 root; unreadable limits cannot rule out hidden ancestors.
            if (directory.RealRootCandidate)
            {
                if (limit.ConfirmedAbsent && limit.Content is null)
                {
                    continue;
                }

                knownHierarchy = false;
            }

            current = ApplyContainerMemory(current, host.Value.TotalBytes, limit.Content, usage, read(directory.Path + "/memory.stat").Content, directory.Unified);
        }

        // Process '/' and limited or namespaced mount roots cannot rule out hidden ancestors.
        return knownHierarchy ? current : current with { HeadroomBytes = null };
    }

    private static SystemSample ApplyZfsMemory(SystemSample host, string? statistics)
    {
        var reclaimable = ParseZfsReclaimable(statistics, host.TotalBytes);
        if (!reclaimable.HasValue)
        {
            return host;
        }

        // MemAvailable may already include this cache. Max is a lower bound without double counting.
        var headroom = Math.Max(host.AvailableBytes, reclaimable.Value);
        return host with
        {
            HeadroomBytes = headroom, ZfsReclaimableBytes = reclaimable,
            HasHeadroomReserve = headroom > Math.Min(536_870_912, host.TotalBytes * .10)
        };
    }

    private static long? ParseZfsReclaimable(string? statistics, long physicalTotal)
    {
        var counters = ParseArcCounters(statistics);
        if (counters is null)
        {
            return null;
        }

        var size = counters["size"];
        var minimum = counters["c_min"];
        var evictable = SumArcEvictable(counters);
        if (size > physicalTotal || minimum > physicalTotal || !evictable.HasValue || evictable > size)
        {
            return null;
        }

        return Math.Min(evictable.Value, Math.Max(0, size - minimum));
    }

    private static Dictionary<string, long>? ParseArcCounters(string? statistics)
    {
        var counters = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var line in (statistics ?? string.Empty).Split('\n'))
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 0 || !IsArcCounter(fields[0]))
            {
                continue;
            }

            if (fields.Length != 3 || fields[1] != "4" || !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                || !counters.TryAdd(fields[0], value))
            {
                return null;
            }
        }

        return counters.Count == 6 ? counters : null;
    }

    private static bool IsArcCounter(string name) => name is "size" or "c_min" || ArcEvictableCounters.Contains(name, StringComparer.Ordinal);

    private static long? SumArcEvictable(Dictionary<string, long> counters)
    {
        var total = 0L;
        foreach (var name in ArcEvictableCounters)
        {
            var value = counters[name];
            if (value > long.MaxValue - total)
            {
                return null;
            }

            total += value;
        }

        return total;
    }

    private static IEnumerable<(string Path, bool Unified, bool RealRootCandidate)> CgroupDirectories(string? memberships, string? mounts)
    {
        var found = false;
        foreach (var group in (memberships ?? string.Empty).Split('\n').Select(MemoryMembership).OfType<CgroupMembership>())
        {
            foreach (var mount in (mounts ?? string.Empty).Split('\n'))
            {
                if (ResolveCgroupMount(group, mount) is not { } resolved)
                {
                    continue;
                }

                found = true;
                var path = resolved.Leaf;
                while (path.Length >= resolved.Root.Length)
                {
                    yield return (path, group.Unified, resolved.RealRootCandidate && path == resolved.Root);
                    if (path == resolved.Root)
                    {
                        break;
                    }

                    path = path[..path.LastIndexOf('/')];
                }
            }
        }

        if (!found)
        {
            yield return ("/sys/fs/cgroup", true, false);
            yield return ("/sys/fs/cgroup/memory", false, false);
        }
    }

    private static CgroupMembership? MemoryMembership(string line)
    {
        var parts = line.Split(':', 3);
        if (parts.Length != 3 || !parts[2].StartsWith('/') || parts[2].Split('/').Any(part => part is "." or ".."))
        {
            return null;
        }

        var unified = parts[0] == "0" && parts[1].Length == 0;
        return unified || parts[1].Split(',').Contains("memory", StringComparer.Ordinal) ? new(parts[2].TrimEnd('/'), unified) : null;
    }

    private static (string Leaf, string Root, bool RealRootCandidate, bool HierarchyRoot)? ResolveCgroupMount(CgroupMembership group, string line)
    {
        var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var separator = Array.IndexOf(fields, "-");
        if (separator < 6 || fields.Length <= separator + 3 || fields[separator + 1] != (group.Unified ? "cgroup2" : "cgroup")
            || (!group.Unified && !fields[separator + 3].Split(',').Contains("memory", StringComparer.Ordinal)))
        {
            return null;
        }

        var mountRoot = MountPath(fields[3]);
        var mountPoint = MountPath(fields[4]);
        if (!mountRoot.StartsWith('/') || mountRoot.Split('/').Any(part => part is "." or "..")
            || !mountPoint.StartsWith('/') || mountPoint.Split('/').Any(part => part is "." or ".."))
        {
            return null;
        }

        var relative = RelativeCgroupPath(group.Path, mountRoot);
        if (relative is null)
        {
            return null;
        }

        var leaf = relative.Length == 0 ? mountPoint : mountPoint.TrimEnd('/') + "/" + relative.TrimStart('/');
        return (leaf, mountPoint, group.Unified && group.Path.Length > 0 && mountRoot == "/", mountRoot == "/");
    }

    private static string? RelativeCgroupPath(string path, string root)
    {
        if (path.Length == 0 || path == root)
        {
            return string.Empty;
        }

        if (root == "/")
        {
            return path;
        }

        return path.StartsWith(root + "/", StringComparison.Ordinal) ? path[root.Length..] : null;
    }

    private static string MountPath(string path)
    {
        var normalized = path.Replace("\\040", " ", StringComparison.Ordinal).Replace("\\011", "\t", StringComparison.Ordinal)
            .Replace("\\012", "\n", StringComparison.Ordinal).Replace("\\134", "\\", StringComparison.Ordinal).TrimEnd('/');
        return normalized.Length == 0 ? "/" : normalized;
    }

    internal static SystemSample? ParseLinuxMemory(string? memory, string? limit, string? usage, string? statistics = null, bool unified = true)
    {
        if (memory is null)
        {
            return null;
        }

        var total = ProcBytes(memory, "MemTotal:");
        var available = ProcBytes(memory, "MemAvailable:");
        if (total <= 0 || available < 0 || available > total)
        {
            return null;
        }

        return ApplyContainerMemory(new(total, available), total, limit, usage, statistics, unified);
    }

    private static SystemSample ApplyContainerMemory(SystemSample current, long hostTotal, string? limit, string? usage, string? statistics, bool unified)
    {
        if (unified && limit?.Trim() == "max")
        {
            return current;
        }

        if (!long.TryParse(limit?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var containerLimit) || containerLimit <= 0)
        {
            return current with { HeadroomBytes = null };
        }

        var allowance = Math.Min(current.AllowanceBytes, containerLimit);
        if (long.TryParse(usage?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var containerUsage) && containerUsage >= 0)
        {
            var workingSet = containerUsage - ReclaimableFileCache(statistics, unified, containerUsage);
            var free = Math.Max(0, containerLimit - workingSet);
            // Relative pressure and absolute headroom can come from different ancestors.
            var headroom = containerUsage <= containerLimit && current.HeadroomBytes.HasValue ? Math.Min(current.HeadroomBytes.Value, free) : (long?)null;
            var hasReserve = current.HasHeadroomReserve && free > Math.Min(536_870_912, containerLimit * .10);
            if (containerLimit <= hostTotal && (double)free / containerLimit <= (double)current.AvailableBytes / current.TotalBytes)
            {
                return new(containerLimit, free)
                {
                    AllowanceBytes = allowance, ContainerPressure = true, HeadroomBytes = headroom,
                    HasHeadroomReserve = hasReserve, ZfsReclaimableBytes = current.ZfsReclaimableBytes
                };
            }

            return current with { AllowanceBytes = allowance, HeadroomBytes = headroom, HasHeadroomReserve = hasReserve };
        }

        return current with { AllowanceBytes = allowance, HeadroomBytes = null };
    }

    private static long ReclaimableFileCache(string? statistics, bool unified, long charge)
    {
        var hierarchicalInactive = unified ? null : StatBytes(statistics, "total_inactive_file");
        var hierarchical = hierarchicalInactive.HasValue;
        var inactive = hierarchicalInactive ?? StatBytes(statistics, "inactive_file");
        if (inactive is not >= 0 || inactive > charge)
        {
            return 0; // Missing/inconsistent evidence cannot manufacture free memory.
        }

        var dirty = DirtyFileCache(statistics, unified, hierarchical);
        var writeback = WritebackFileCache(statistics, unified, hierarchical);
        if (dirty < 0 || writeback < 0)
        {
            return 0;
        }

        // Inactive filesystem cache is reclaimable, but dirty/writeback charges
        // remain pressure. The hard cgroup limit independently bounds heap admission.
        var clean = inactive.Value - Math.Min(inactive.Value, dirty);
        return clean - Math.Min(clean, writeback);
    }

    private static long DirtyFileCache(string? statistics, bool unified, bool hierarchical)
    {
        var field = unified ? "file_dirty" : "dirty";
        return StatBytes(statistics, hierarchical ? "total_dirty" : field) ?? -1;
    }

    private static long WritebackFileCache(string? statistics, bool unified, bool hierarchical)
    {
        var field = unified ? "file_writeback" : "writeback";
        return StatBytes(statistics, hierarchical ? "total_writeback" : field) ?? -1;
    }

    private static long? StatBytes(string? statistics, string field)
    {
        long? found = null;
        foreach (var line in (statistics ?? string.Empty).Split('\n'))
        {
            var separator = line.IndexOfAny([' ', '\t']);
            if (line == field)
            {
                return -1; // A named counter with no value is malformed, even beside a valid duplicate.
            }

            if (separator <= 0 || line[..separator] != field)
            {
                continue;
            }

            if (found.HasValue)
            {
                return -1; // Duplicate kernel counters are not reliable reclamation evidence.
            }

            found = long.TryParse(line[(separator + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : -1;
        }

        return found;
    }

    private static long ProcBytes(string memory, string field)
    {
        foreach (var line in memory.Split('\n'))
        {
            if (!line.StartsWith(field, StringComparison.Ordinal))
            {
                continue;
            }

            var parts = line[field.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return parts.Length == 2 && parts[1] == "kB" && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value <= long.MaxValue / 1024
                ? value * 1024
                : -1;
        }

        return -1;
    }

    internal static string? ReadOptional(string path)
        => ReadEvidence(path).Content;

    internal static (string? Content, bool ConfirmedAbsent) ReadEvidence(string path, Func<string, string>? read = null)
    {
        try
        {
            return (read is null ? File.ReadAllText(path) : read(path), false);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (null, false);
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", EntryPoint = "GlobalMemoryStatusEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadMemoryStatus(ref MemoryStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        internal uint Length;
        internal uint Load;
        internal ulong TotalPhysical;
        internal ulong AvailablePhysical;
        internal ulong TotalPageFile;
        internal ulong AvailablePageFile;
        internal ulong TotalVirtual;
        internal ulong AvailableVirtual;
        internal ulong AvailableExtendedVirtual;
    }

    internal readonly record struct ManagedSample(long GcIndex, long LoadBytes, long ThresholdBytes, long HeapBytes, long AvailableBytes, int Processors);

    private readonly record struct CgroupMembership(string Path, bool Unified);

    private readonly record struct SystemObservation(SystemSample? Sample, long ObservedAt, long ProbeOrder);

    internal readonly record struct SystemSample(long TotalBytes, long AvailableBytes)
    {
        internal long AllowanceBytes { get; init; } = TotalBytes;

        internal long? HeadroomBytes { get; init; } = AvailableBytes >= 0 && AvailableBytes <= TotalBytes ? AvailableBytes : null;

        internal long? ZfsReclaimableBytes { get; init; }

        internal bool HasHeadroomReserve { get; init; } = AvailableBytes > Math.Min(536_870_912, TotalBytes * .10);

        internal bool ContainerPressure { get; init; }
    }
}
