using System;
using System.Threading;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Common;

/// <summary>Read-only runtime pressure admission; defers new work without truncating candidate populations or deleting data.</summary>
public sealed class ResourceBudget
{
    private readonly Func<ResourceUsage> _capture;
    private readonly Func<ResourceUsage> _captureBeforeCatalogRead;
    private long _deferrals;

    /// <summary>Initializes a new instance of the <see cref="ResourceBudget"/> class without forcing garbage collection.</summary>
    public ResourceBudget()
        : this(new RuntimeResourceSampler())
    {
    }

    internal ResourceBudget(Func<ResourceUsage> capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        _capture = capture;
        _captureBeforeCatalogRead = capture;
    }

    internal ResourceBudget(RuntimeResourceSampler sampler)
    {
        ArgumentNullException.ThrowIfNull(sampler);
        _capture = sampler.Capture;
        _captureBeforeCatalogRead = sampler.CaptureBeforeCatalogRead;
    }

    internal long Deferrals => Interlocked.Read(ref _deferrals);

    internal int ResponseLimit => Capture().AvailableMemoryBytes is > 0 and < 1_073_741_824 ? 1 : 4;

    internal int WorkerLimit
    {
        get
        {
            var usage = Capture();
            return usage.AvailableMemoryBytes is > 0 and < 536_870_912 ? 1 : Math.Clamp(usage.ProcessorCount / 2, 1, 4);
        }
    }

    internal ResourceUsage Capture() => _capture();

    internal void RequireCapacity() => RequireCapacity(Capture());

    internal bool TryRequireCapacity() => TryAdmit(Capture());

    internal void RequireCapacityBeforeCatalogRead() => RequireCapacity(_captureBeforeCatalogRead());

    private void RequireCapacity(ResourceUsage usage)
    {
        if (!TryAdmit(usage))
        {
            throw new InvalidOperationException("New recommendation/provider work deferred under runtime memory pressure; existing results and evidence remain retained.");
        }
    }

    private bool TryAdmit(ResourceUsage usage)
    {
        if (!usage.IsPressured)
        {
            return true;
        }

        Interlocked.Increment(ref _deferrals);
        return false;
    }
}
