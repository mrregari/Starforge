using Starforge.Server.Diagnostics;
using Xunit;

namespace Starforge.Tests;

public sealed class ServerTickProfilerTests
{
    [Fact]
    public void ReportsPercentilesBudgetAndAverageAllocationsForCompletedWindow()
    {
        ServerTickPerformanceReport? report = null;
        var profiler = new ServerTickProfiler(
            completed => report = completed,
            windowSize: 5,
            timestampFrequency: 1_000);

        long[] durations = [1, 10, 20, 30, 50];
        long[] allocations = [100, 200, 300, 400, 500];
        for (int index = 0; index < durations.Length; index++)
        {
            profiler.Record(
                durations[index],
                allocations[index],
                simulationTick: index + 1,
                connectedClients: 2,
                activeSectors: 1,
                loadedSectors: 3,
                collisionMetrics: new ServerDynamicCollisionMetrics(
                    10 + index,
                    20 + index,
                    2 + index,
                    3 + index,
                    1 + index,
                    index));
        }

        Assert.NotNull(report);
        Assert.Equal(1, report.Value.FirstTick);
        Assert.Equal(5, report.Value.LastTick);
        Assert.Equal(5, report.Value.SampleCount);
        Assert.Equal(20d, report.Value.P50Milliseconds);
        Assert.Equal(50d, report.Value.P95Milliseconds);
        Assert.Equal(50d, report.Value.P99Milliseconds);
        Assert.Equal(50d, report.Value.MaximumMilliseconds);
        Assert.Equal(3, report.Value.OverBudgetTicks);
        Assert.Equal(300L, report.Value.AverageAllocatedBytesPerTick);
        Assert.Equal(2, report.Value.ConnectedClients);
        Assert.Equal(1, report.Value.ActiveSectors);
        Assert.Equal(3, report.Value.LoadedSectors);
        Assert.Equal(12d, report.Value.AverageDynamicBodies);
        Assert.Equal(22d, report.Value.AverageBroadphaseCandidateChecks);
        Assert.Equal(4d, report.Value.AverageBroadphasePairs);
        Assert.Equal(5d, report.Value.AverageNarrowphaseTests);
        Assert.Equal(3d, report.Value.AverageResolvedContacts);
        Assert.Equal(2d, report.Value.AverageSweptContacts);
    }

    [Fact]
    public void DoesNotReportPartialWindowAndResetsAfterCompletedWindow()
    {
        var reports = new List<ServerTickPerformanceReport>();
        var profiler = new ServerTickProfiler(
            reports.Add,
            windowSize: 2,
            timestampFrequency: 1_000);

        profiler.Record(20, 128, 1, 1, 1, 1);
        Assert.Empty(reports);

        profiler.Record(10, 256, 2, 1, 1, 1);
        Assert.Single(reports);
        Assert.Equal(1, reports[0].FirstTick);
        Assert.Equal(2, reports[0].LastTick);
        Assert.Equal(1, reports[0].OverBudgetTicks);

        profiler.Record(1, 64, 3, 0, 0, 1);
        Assert.Single(reports);

        profiler.Record(2, 64, 4, 0, 0, 1);
        Assert.Equal(2, reports.Count);
        Assert.Equal(3, reports[1].FirstTick);
        Assert.Equal(4, reports[1].LastTick);
        Assert.Equal(0, reports[1].OverBudgetTicks);
        Assert.Equal(64L, reports[1].AverageAllocatedBytesPerTick);
    }

    [Fact]
    public void RejectsNegativeMeasurements()
    {
        var profiler = new ServerTickProfiler(_ => { }, windowSize: 1, timestampFrequency: 1_000);

        Assert.Throws<ArgumentOutOfRangeException>(() => profiler.Record(-1, 0, 1, 0, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => profiler.Record(0, -1, 1, 0, 0, 0));
    }
}
