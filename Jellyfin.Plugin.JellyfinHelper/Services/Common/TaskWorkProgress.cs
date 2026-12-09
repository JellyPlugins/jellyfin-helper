using System;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Common;

/// <summary>Observations must never change scoring, persistence or cancellation outcomes.</summary>
internal static class TaskWorkProgress
{
    internal static void Report(IProgress<double>? observer, double value)
    {
        try
        {
            observer?.Report(value);
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            // A failed observer is not a failed work unit.
        }
    }
}
