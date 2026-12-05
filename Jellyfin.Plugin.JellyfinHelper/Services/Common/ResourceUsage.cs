namespace Jellyfin.Plugin.JellyfinHelper.Services.Common;

/// <summary>Actual process/runtime memory measurements, not a promise of a hard operating-system RAM limit.</summary>
/// <param name="MemoryLoadBytes">Runtime-observed system memory load.</param>
/// <param name="MemoryThresholdBytes">Runtime high-memory threshold, or zero when unavailable.</param>
/// <param name="HeapBytes">Currently allocated managed memory without a forced collection.</param>
/// <param name="AvailableMemoryBytes">Runtime/container memory allowance, or zero when unavailable.</param>
/// <param name="ProcessorCount">Available logical processors.</param>
public sealed record ResourceUsage(long MemoryLoadBytes, long MemoryThresholdBytes, long HeapBytes, long AvailableMemoryBytes, int ProcessorCount)
{
    /// <summary>Gets the pressure evidence source; stale GC load never acts as indefinite current OS evidence.</summary>
    public string? MemoryEvidence { get; init; }

    /// <summary>Gets the age of the last observed collection sample; OS and heap measurements remain independent.</summary>
    public double? GcObservationAgeSeconds { get; init; }

    /// <summary>Gets a value indicating whether new work should be deferred before allocating another inventory or response.</summary>
    public bool IsPressured => (MemoryThresholdBytes > 0 && MemoryLoadBytes >= MemoryThresholdBytes * .90)
        || (AvailableMemoryBytes > 0 && HeapBytes >= AvailableMemoryBytes * .70);
}
