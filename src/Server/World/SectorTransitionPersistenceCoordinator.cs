using GameShared.World;

namespace Starforge.Server.World;

/// <summary>Результат durable commit межсекторного переноса.</summary>
internal readonly record struct SectorTransitionPersistenceResult(
    bool DestinationSaved,
    bool SourceCleanupSaved,
    Exception? DestinationFailure,
    Exception? SourceCleanupFailure);

/// <summary>
/// Сохраняет переход в порядке destination → source.
/// Snapshot назначения имеет более новый SavedAtUtc; если очистка source не удаётся,
/// уже сохранённое назначение остаётся authoritative для reconnect reconciliation.
/// </summary>
internal static class SectorTransitionPersistenceCoordinator
{
    internal static async Task<SectorTransitionPersistenceResult> PersistAsync(
        SectorRuntimeManager sectorRuntimes,
        SectorSnapshot sourceSnapshot,
        SectorSnapshot destinationSnapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sectorRuntimes);
        ArgumentNullException.ThrowIfNull(sourceSnapshot);
        ArgumentNullException.ThrowIfNull(destinationSnapshot);

        if (sourceSnapshot.SectorId == destinationSnapshot.SectorId)
        {
            throw new ArgumentException(
                "Исходный и целевой snapshots должны принадлежать разным секторам.",
                nameof(destinationSnapshot));
        }

        if (destinationSnapshot.SavedAtUtc <= sourceSnapshot.SavedAtUtc)
        {
            throw new InvalidDataException(
                "Snapshot целевого сектора должен иметь более новый timestamp, чем исходный.");
        }

        try
        {
            // Commit destination first. Startup reconciliation chooses it if source cleanup is interrupted.
            await sectorRuntimes.SaveSnapshotsAsync([destinationSnapshot], cancellationToken);
        }
        catch (Exception exception)
        {
            return new SectorTransitionPersistenceResult(
                DestinationSaved: false,
                SourceCleanupSaved: false,
                DestinationFailure: exception,
                SourceCleanupFailure: null);
        }

        try
        {
            await sectorRuntimes.SaveSnapshotsAsync([sourceSnapshot], cancellationToken);
            return new SectorTransitionPersistenceResult(
                DestinationSaved: true,
                SourceCleanupSaved: true,
                DestinationFailure: null,
                SourceCleanupFailure: null);
        }
        catch (Exception exception)
        {
            // Destination is durable and has a strictly newer timestamp. Do not roll back.
            return new SectorTransitionPersistenceResult(
                DestinationSaved: true,
                SourceCleanupSaved: false,
                DestinationFailure: null,
                SourceCleanupFailure: exception);
        }
    }
}
