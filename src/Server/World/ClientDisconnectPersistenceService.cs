using Engine.Entities;
using Engine.Structures;
using GameShared.Components;

namespace Starforge.Server.World;

/// <summary>Снимки, снятые в момент завершения сетевой сессии.</summary>
internal sealed record ClientDisconnectPersistenceSnapshots(
    Guid PlayerId,
    BuilderRoomSnapshot? BuilderRoom,
    SectorSnapshot? Sector);

/// <summary>Итог независимых записей Builder-комнаты и секторного snapshot.</summary>
internal readonly record struct ClientDisconnectPersistenceResult(
    bool BuilderSaved,
    bool SectorSaved);

/// <summary>
/// Разделяет короткую синхронную фазу отключения и дисковую запись:
/// capture/control reset/detach выполняются под simulation lock, запись — после его освобождения.
/// </summary>
internal static class ClientDisconnectPersistenceService
{
    /// <summary>
    /// Снимает состояние Builder и сектора и отсоединяет игрока.
    /// Вызывающий код обязан удерживать общий simulation lock.
    /// Корабль игрока не удаляется из ECS и остаётся доступен остальным клиентам сектора.
    /// </summary>
    internal static ClientDisconnectPersistenceSnapshots CaptureUnderSimulationLock(
        Guid playerId,
        long controlledEntityId,
        BlockStructure builderWorld,
        string contentHash,
        SectorRuntime runtime,
        FileBuilderRoomStore? builderRoomStore,
        SectorRuntimeManager sectorRuntimes,
        Action<string>? log = null)
    {
        if (playerId == Guid.Empty)
            throw new ArgumentException("PlayerId не может быть пустым.", nameof(playerId));
        if (controlledEntityId <= 0)
            throw new ArgumentOutOfRangeException(nameof(controlledEntityId));
        ArgumentNullException.ThrowIfNull(builderWorld);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(sectorRuntimes);

        BuilderRoomSnapshot? builderSnapshot = null;
        SectorSnapshot? sectorSnapshot = null;

        if (builderRoomStore is not null)
        {
            try
            {
                builderSnapshot = BuilderRoomSnapshotService.Capture(
                    playerId,
                    contentHash,
                    builderWorld);
            }
            catch (Exception exception)
            {
                log?.Invoke(
                    $"Не удалось создать финальный снимок Builder игрока {playerId}: {exception.Message}");
            }
        }

        // Disconnect only neutralizes input. The published ship remains a normal world entity.
        if (runtime.Entities.TryGet(controlledEntityId, out Entity? ownedShip)
            && ownedShip is not null
            && ownedShip.TryGetComponent<ShipOwnershipComponent>(out ShipOwnershipComponent? ownership)
            && ownership is not null
            && ownership.OwnerPlayerId == playerId
            && ownedShip.TryGetComponent<ShipControlComponent>(out ShipControlComponent? control)
            && control is not null)
        {
            control.SetInput(ShipControlState.Neutral);
        }

        if (sectorRuntimes.PersistenceEnabled)
        {
            try
            {
                sectorSnapshot = SectorSnapshotService.Capture(runtime);
            }
            catch (Exception exception)
            {
                log?.Invoke(
                    $"Не удалось создать финальный снимок сектора {runtime.Id}: {exception.Message}");
            }
        }

        sectorRuntimes.DetachPlayer(runtime);
        return new ClientDisconnectPersistenceSnapshots(playerId, builderSnapshot, sectorSnapshot);
    }

    /// <summary>
    /// Записывает уже подготовленные снимки без simulation lock.
    /// Ошибки двух хранилищ независимы: отказ Builder не отменяет sector save и наоборот.
    /// </summary>
    internal static async Task<ClientDisconnectPersistenceResult> PersistAsync(
        ClientDisconnectPersistenceSnapshots snapshots,
        FileBuilderRoomStore? builderRoomStore,
        SectorRuntimeManager sectorRuntimes,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentNullException.ThrowIfNull(sectorRuntimes);

        bool builderSaved = false;
        bool sectorSaved = false;

        if (snapshots.BuilderRoom is not null && builderRoomStore is not null)
        {
            try
            {
                await builderRoomStore.SaveAsync(snapshots.BuilderRoom, CancellationToken.None);
                builderSaved = true;
                log?.Invoke(
                    $"Builder-комната игрока {snapshots.PlayerId} сохранена при отключении.");
            }
            catch (Exception exception)
            {
                log?.Invoke(
                    $"Ошибка финального сохранения Builder игрока {snapshots.PlayerId}: {exception}");
            }
        }

        if (snapshots.Sector is not null)
        {
            try
            {
                await sectorRuntimes.SaveSnapshotsAsync([snapshots.Sector], CancellationToken.None);
                sectorSaved = true;
                log?.Invoke(
                    $"Состояние сектора {snapshots.Sector.SectorId} с кораблём игрока {snapshots.PlayerId} сохранено после отключения.");
            }
            catch (Exception exception)
            {
                log?.Invoke(
                    $"Ошибка сохранения корабля после отключения игрока {snapshots.PlayerId}: {exception}");
            }
        }

        return new ClientDisconnectPersistenceResult(builderSaved, sectorSaved);
    }
}
