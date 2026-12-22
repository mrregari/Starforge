using System.Diagnostics;

namespace Starforge.Server.Diagnostics;

/// <summary>Статистика фиксированного окна измерений серверного игрового тика.</summary>
public readonly record struct ServerTickPerformanceReport(
    long FirstTick,
    long LastTick,
    int SampleCount,
    double P50Milliseconds,
    double P95Milliseconds,
    double P99Milliseconds,
    double MaximumMilliseconds,
    int OverBudgetTicks,
    long AverageAllocatedBytesPerTick,
    int ConnectedClients,
    int ActiveSectors,
    int LoadedSectors,
    double AverageDynamicBodies,
    double AverageBroadphaseCandidateChecks,
    double AverageBroadphasePairs,
    double AverageNarrowphaseTests,
    double AverageResolvedContacts,
    double AverageSweptContacts);

/// <summary>
/// Собирает время и managed allocations серверного Update без выделений памяти на каждом тике.
/// Процентили и лог формируются раз в окно, вне измеряемого вызова Update.
/// </summary>
public sealed class ServerTickProfiler
{
    public const int DefaultWindowSize = 300;
    public const double TargetTickMilliseconds = 1000d / 60d;

    private readonly long _timestampFrequency;
    private readonly double _budgetTimestampTicks;
    private readonly long[] _durationSamples;
    private readonly long[] _sortedDurationSamples;
    private readonly long[] _allocationSamples;
    private readonly Action<ServerTickPerformanceReport> _onWindowCompleted;

    private int _sampleCount;
    private int _overBudgetTickCount;
    private long _firstTick;
    private long _totalDynamicBodies;
    private long _totalBroadphaseCandidateChecks;
    private long _totalBroadphasePairs;
    private long _totalNarrowphaseTests;
    private long _totalResolvedContacts;
    private long _totalSweptContacts;

    public ServerTickProfiler(
        Action<ServerTickPerformanceReport> onWindowCompleted,
        int windowSize = DefaultWindowSize,
        long timestampFrequency = 0)
    {
        _onWindowCompleted = onWindowCompleted
            ?? throw new ArgumentNullException(nameof(onWindowCompleted));
        if (windowSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(windowSize));

        _timestampFrequency = timestampFrequency > 0
            ? timestampFrequency
            : Stopwatch.Frequency;
        _budgetTimestampTicks = _timestampFrequency * (TargetTickMilliseconds / 1000d);
        _durationSamples = new long[windowSize];
        _sortedDurationSamples = new long[windowSize];
        _allocationSamples = new long[windowSize];
    }

    /// <summary>Добавляет один замер networkServer.Update.</summary>
    public void Record(
        long elapsedTimestampTicks,
        long allocatedBytes,
        long simulationTick,
        int connectedClients,
        int activeSectors,
        int loadedSectors,
        ServerDynamicCollisionMetrics collisionMetrics = default)
    {
        if (elapsedTimestampTicks < 0)
            throw new ArgumentOutOfRangeException(nameof(elapsedTimestampTicks));
        if (allocatedBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(allocatedBytes));
        if (simulationTick < 0)
            throw new ArgumentOutOfRangeException(nameof(simulationTick));
        if (connectedClients < 0 || activeSectors < 0 || loadedSectors < 0)
            throw new ArgumentOutOfRangeException(nameof(connectedClients));
        if (collisionMetrics.BodyCount < 0
            || collisionMetrics.BroadphaseCandidateChecks < 0
            || collisionMetrics.BroadphasePairs < 0
            || collisionMetrics.NarrowphaseTests < 0
            || collisionMetrics.ResolvedContacts < 0
            || collisionMetrics.SweptContacts < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(collisionMetrics));
        }

        if (_sampleCount == 0)
            _firstTick = simulationTick;

        _durationSamples[_sampleCount] = elapsedTimestampTicks;
        _allocationSamples[_sampleCount] = allocatedBytes;
        if (elapsedTimestampTicks > _budgetTimestampTicks)
            _overBudgetTickCount++;

        _totalDynamicBodies += collisionMetrics.BodyCount;
        _totalBroadphaseCandidateChecks += collisionMetrics.BroadphaseCandidateChecks;
        _totalBroadphasePairs += collisionMetrics.BroadphasePairs;
        _totalNarrowphaseTests += collisionMetrics.NarrowphaseTests;
        _totalResolvedContacts += collisionMetrics.ResolvedContacts;
        _totalSweptContacts += collisionMetrics.SweptContacts;

        _sampleCount++;
        if (_sampleCount < _durationSamples.Length)
            return;

        CompleteWindow(simulationTick, connectedClients, activeSectors, loadedSectors);
    }

    private void CompleteWindow(
        long lastTick,
        int connectedClients,
        int activeSectors,
        int loadedSectors)
    {
        Array.Copy(_durationSamples, _sortedDurationSamples, _sampleCount);
        Array.Sort(_sortedDurationSamples, 0, _sampleCount);

        long totalAllocatedBytes = 0;
        for (int index = 0; index < _sampleCount; index++)
            totalAllocatedBytes += _allocationSamples[index];

        var report = new ServerTickPerformanceReport(
            FirstTick: _firstTick,
            LastTick: lastTick,
            SampleCount: _sampleCount,
            P50Milliseconds: ToMilliseconds(GetPercentile(0.50d)),
            P95Milliseconds: ToMilliseconds(GetPercentile(0.95d)),
            P99Milliseconds: ToMilliseconds(GetPercentile(0.99d)),
            MaximumMilliseconds: ToMilliseconds(_sortedDurationSamples[_sampleCount - 1]),
            OverBudgetTicks: _overBudgetTickCount,
            AverageAllocatedBytesPerTick: totalAllocatedBytes / _sampleCount,
            ConnectedClients: connectedClients,
            ActiveSectors: activeSectors,
            LoadedSectors: loadedSectors,
            AverageDynamicBodies: _totalDynamicBodies / (double)_sampleCount,
            AverageBroadphaseCandidateChecks: _totalBroadphaseCandidateChecks / (double)_sampleCount,
            AverageBroadphasePairs: _totalBroadphasePairs / (double)_sampleCount,
            AverageNarrowphaseTests: _totalNarrowphaseTests / (double)_sampleCount,
            AverageResolvedContacts: _totalResolvedContacts / (double)_sampleCount,
            AverageSweptContacts: _totalSweptContacts / (double)_sampleCount);

        _sampleCount = 0;
        _overBudgetTickCount = 0;
        _totalDynamicBodies = 0;
        _totalBroadphaseCandidateChecks = 0;
        _totalBroadphasePairs = 0;
        _totalNarrowphaseTests = 0;
        _totalResolvedContacts = 0;
        _totalSweptContacts = 0;
        _onWindowCompleted(report);
    }

    private long GetPercentile(double percentile)
    {
        int index = (int)Math.Ceiling(percentile * _sampleCount) - 1;
        return _sortedDurationSamples[Math.Clamp(index, 0, _sampleCount - 1)];
    }

    private double ToMilliseconds(long timestampTicks) =>
        timestampTicks * 1000d / _timestampFrequency;
}
