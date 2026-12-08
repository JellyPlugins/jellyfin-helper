using System;
using System.Threading;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;

namespace Jellyfin.Plugin.JellyfinHelper.ScheduledTasks;

/// <summary>Serializes bounded phase observations without allowing stale callbacks to finish a job.</summary>
/// <param name="parent">The overall progress observer.</param>
/// <param name="reportFailure">Optional observation failure diagnostic.</param>
internal sealed class HelperTaskProgress(IProgress<double> parent, Action<Exception>? reportFailure = null)
{
    private readonly Lock _gate = new();
    private int _phase;
    private double _reported;
    private bool _completed;

    internal IProgress<double> BeginPhase(double start, double end)
    {
        lock (_gate)
        {
            var phase = ++_phase;
            return new Phase(this, phase, start, end);
        }
    }

    internal void Complete()
    {
        lock (_gate)
        {
            _completed = true;
            Forward(100);
        }
    }

    private void Report(int phase, double start, double end, double value)
    {
        lock (_gate)
        {
            if (_completed || phase != _phase || !double.IsFinite(value))
            {
                return;
            }

            var mapped = Math.Clamp(start + ((Math.Clamp(value, 0, 100) / 100) * (end - start)), 0, 99.9);
            if (mapped < _reported || (mapped - _reported < 0.1 && value > 0 && value < 100))
            {
                return;
            }

            _reported = mapped;
            Forward(mapped);
        }
    }

    private void Forward(double value)
    {
        try
        {
            parent.Report(value);
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            reportFailure?.Invoke(exception);
        }
    }

    private sealed class Phase(HelperTaskProgress owner, int phase, double start, double end) : IProgress<double>
    {
        public void Report(double value) => owner.Report(phase, start, end, value);
    }
}
