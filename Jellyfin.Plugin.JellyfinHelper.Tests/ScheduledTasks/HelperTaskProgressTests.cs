using Jellyfin.Plugin.JellyfinHelper.ScheduledTasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.ScheduledTasks;

public sealed class HelperTaskProgressTests
{
    [Fact]
    public void CompletionIsReservedForTheOwnerAndOldPhaseCallbacksAreIgnored()
    {
        var values = new List<double>();
        var reporting = new HelperTaskProgress(new InlineProgress(values.Add));
        var first = reporting.BeginPhase(0, 50);
        first.Report(25);
        first.Report(10);
        first.Report(double.NaN);
        first.Report(double.PositiveInfinity);
        Assert.Equal([12.5], values);
        first.Report(200);
        var last = reporting.BeginPhase(50, 100);
        first.Report(100);
        last.Report(100);
        Assert.Equal(99.9, values[^1]);
        Assert.DoesNotContain(100, values);
        reporting.Complete();
        last.Report(0);
        Assert.Equal(100, values[^1]);
        Assert.Equal(4, values.Count);
    }

    [Fact]
    public void SmallObservationsAreCoalescedWithoutLosingPhaseBoundaries()
    {
        var values = new List<double>();
        var reporting = new HelperTaskProgress(new InlineProgress(values.Add));
        var phase = reporting.BeginPhase(0, 50);
        phase.Report(0);
        phase.Report(0.01);
        phase.Report(1);
        phase.Report(100);
        Assert.Equal([0, 0.5, 50], values);
    }

    [Fact]
    public void ObserverFailuresDoNotChangeWorkOutcomes()
    {
        var failures = 0;
        var reporting = new HelperTaskProgress(new InlineProgress(_ => throw new IOException("observer")), _ => failures++);
        reporting.BeginPhase(0, 100).Report(50);
        reporting.Complete();
        Assert.Equal(2, failures);
        TaskWorkProgress.Report(new InlineProgress(_ => throw new IOException("observer")), 50);
        TaskWorkProgress.Report(null, 50);
        var noDiagnostic = new HelperTaskProgress(new InlineProgress(_ => throw new IOException("observer")));
        noDiagnostic.BeginPhase(0, 100).Report(50);
        noDiagnostic.Complete();
    }

    [Fact]
    public async Task ConcurrentCompletedWorkIsReportedMonotonically()
    {
        var values = new List<double>();
        var reporting = new HelperTaskProgress(new InlineProgress(values.Add));
        var phase = reporting.BeginPhase(0, 100);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(value => Task.Run(() => phase.Report(value * 5.0), TestContext.Current.CancellationToken)));
        reporting.Complete();
        Assert.Equal(100, values[^1]);
        Assert.True(values.Zip(values.Skip(1)).All(pair => pair.First <= pair.Second));
    }

    private sealed class InlineProgress(Action<double> action) : IProgress<double>
    {
        public void Report(double value) => action(value);
    }
}
