using GameShared.World;

namespace Starforge.Server.World;

/// <summary>Результат одной атомарно упорядоченной операции sector autosave.</summary>
public readonly record struct SectorAutosaveResult(int SavedSectorCount, int UnloadedRuntimeCount);

/// <summary>
/// Координирует capture → durable save → unload для неактивных секторных runtime.
/// Simulation lock разделяется с серверным tick/connection lifecycle и удерживается
/// только во время чтения/изменения ECS и sector registry, но не во время дискового I/O.
/// </summary>
public sealed class SectorAutosaveCoordinator
{
    private readonly SectorRuntimeManager _runtimes;
    private readonly object _simulationLock;

    public SectorAutosaveCoordinator(SectorRuntimeManager runtimes, object simulationLock)
    {
        _runtimes = runtimes ?? throw new ArgumentNullException(nameof(runtimes));
        _simulationLock = simulationLock ?? throw new ArgumentNullException(nameof(simulationLock));
    }

    /// <summary>
    /// Сохраняет snapshot всех загруженных секторов и только после успеха выгружает
    /// runtime, которые были неактивны при capture и остаются неактивными к моменту unload.
    /// При ошибке сохранения исключение передаётся вызывающему коду, а выгрузка не выполняется.
    /// </summary>
    public async Task<SectorAutosaveResult> SaveAndUnloadInactiveAsync(
        CancellationToken cancellationToken = default)
    {
        SectorSnapshot[] snapshots;
        SectorId[] inactiveAtCapture;

        lock (_simulationLock)
        {
            snapshots = _runtimes.CaptureSnapshots();
            inactiveAtCapture = _runtimes.LoadedRuntimes
                .Where(static runtime => !runtime.IsActive)
                .Select(static runtime => runtime.Id)
                .ToArray();
        }

        await _runtimes.SaveSnapshotsAsync(snapshots, cancellationToken);

        int unloaded;
        lock (_simulationLock)
            unloaded = _runtimes.UnloadInactive(inactiveAtCapture);

        return new SectorAutosaveResult(snapshots.Length, unloaded);
    }
}
