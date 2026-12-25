using Engine.Entities;
using GameShared.Components;
using GameShared.World;

namespace Starforge.Server.World;

/// <summary>Сущность корабля-владельца в конкретном загруженном секторе.</summary>
internal readonly record struct OwnedShipLocation(SectorRuntime Runtime, Entity Entity);

/// <summary>
/// Находит единственный действующий корабль владельца и согласует аварийные копии
/// между секторными snapshots. Вызывающая сторона обязана удерживать simulation lock.
/// </summary>
internal static class OwnedShipReconciliationService
{
    internal static OwnedShipLocation? FindOwnedShip(
        SectorRuntimeManager sectorRuntimes,
        Guid ownerPlayerId,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(sectorRuntimes);
        if (ownerPlayerId == Guid.Empty)
            throw new ArgumentException("PlayerId не может быть пустым.", nameof(ownerPlayerId));

        // В текущей development-галактике число секторов фиксировано и невелико.
        // Когда появится процедурная галактика, полный scan заменится постоянным owner index.
        var shipsById = new Dictionary<Guid, OwnedShipLocation>();
        var staleDuplicates = new List<OwnedShipLocation>();
        var destroyedOwnedShips = new List<OwnedShipLocation>();
        foreach (SectorRuntime runtime in sectorRuntimes.LoadedRuntimes.ToArray())
        foreach (Entity entity in runtime.Entities.All)
        {
            if (!entity.TryGetComponent<ShipOwnershipComponent>(out ShipOwnershipComponent? ownership)
                || ownership is null)
            {
                continue;
            }

            if (ownership.ShipId == Guid.Empty || ownership.OwnerPlayerId == Guid.Empty
                || !entity.TryGetComponent<ShipStructureComponent>(out ShipStructureComponent? structure)
                || structure is null)
            {
                throw new InvalidDataException("Найден корабль с некорректной идентичностью или структурой.");
            }

            var candidate = new OwnedShipLocation(runtime, entity);
            if (structure.Structure.IsDestroyed)
            {
                // Не трогаем wreck другого всё ещё подключённого игрока. Его владелец
                // очистит сущность при своём следующем входе; собственный wreck удаляем сейчас.
                if (ownership.OwnerPlayerId == ownerPlayerId)
                    destroyedOwnedShips.Add(candidate);
                continue;
            }

            if (!runtime.Sectors.TryGetSector(entity.Id, out SectorId sectorId) || sectorId != runtime.Id)
                throw new InvalidDataException("Найден корабль с некорректным секторным членством.");

            if (!shipsById.TryGetValue(ownership.ShipId, out OwnedShipLocation existing))
            {
                shipsById.Add(ownership.ShipId, candidate);
                continue;
            }

            ShipOwnershipComponent existingOwnership = existing.Entity.GetComponent<ShipOwnershipComponent>();
            if (existingOwnership.OwnerPlayerId != ownership.OwnerPlayerId)
                throw new InvalidDataException("Один ShipId назначен разным владельцам.");

            // Межсекторный перенос пишет новый сектор первым. Если процесс остановился
            // до очистки старого файла, более свежий snapshot указывает авторитетное место корабля.
            if (runtime.LastSavedAtUtc > existing.Runtime.LastSavedAtUtc)
            {
                staleDuplicates.Add(existing);
                shipsById[ownership.ShipId] = candidate;
            }
            else if (runtime.LastSavedAtUtc < existing.Runtime.LastSavedAtUtc)
            {
                staleDuplicates.Add(candidate);
            }
            else
            {
                throw new InvalidDataException(
                    $"Найден неоднозначный дубликат ShipId {ownership.ShipId}: снимки имеют одинаковую версию времени.");
            }
        }

        foreach (OwnedShipLocation stale in staleDuplicates)
        {
            SectorEntityLifecycleService.Despawn(stale.Runtime, stale.Entity.Id);
            log?.Invoke(
                $"Удалена устаревшая копия корабля {stale.Entity.GetComponent<ShipOwnershipComponent>().ShipId} из сектора {stale.Runtime.Id}.");
        }

        foreach (OwnedShipLocation destroyed in destroyedOwnedShips)
        {
            SectorEntityLifecycleService.Despawn(destroyed.Runtime, destroyed.Entity.Id);
            log?.Invoke(
                $"Удалён уничтоженный корабль {destroyed.Entity.GetComponent<ShipOwnershipComponent>().ShipId}; " +
                $"личный чертёж игрока {ownerPlayerId} сохранён отдельно в Builder.");
        }

        OwnedShipLocation[] ownedShips = shipsById.Values
            .Where(location => location.Entity.GetComponent<ShipOwnershipComponent>().OwnerPlayerId == ownerPlayerId)
            .ToArray();

        if (ownedShips.Length > 1)
            throw new InvalidDataException("Найдено несколько основных кораблей одного владельца; автоматическое создание нового запрещено.");

        return ownedShips.Length == 0 ? null : ownedShips[0];
    }


}
