using System.Numerics;
using Engine.Entities;
using Engine.Structures;
using Engine.World;
using GameShared.Components;
using GameShared.World;
using GameShared.Networking;

namespace Starforge.Server.World;

/// <summary>Результат авторитетного изменения ресурсов/состояния корабля.</summary>
internal readonly record struct SectorResourceCommandResult(
    bool Accepted,
    string Message,
    long StationEntityId = 0,
    long RepairedShipId = 0);

/// <summary>
/// Выполняет авторитетные gameplay-команды добычи, доставки руды и ремонта.
/// Вызывающая сторона обязана сериализовать изменения мира под simulation lock;
/// этот сервис не отправляет сетевые сообщения и не меняет revision клиента.
/// </summary>
internal static class SectorResourceCommandService
{
    private const string MiningLaserPrototype = "block_mining_laser";
    private const string MiningStationPrototype = "station_mining_outpost";
    private const float InteractionRange = 24f;
    private const int MiningUnitsPerCommand = 25;
    private const int HealthPerIronOre = 10;

    internal static SectorResourceCommandResult ExecuteMining(
        SectorRuntime runtime,
        Guid playerId,
        long controlledShipId,
        bool isBuilderMode,
        ClientAsteroidMiningCommand command)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(command);

        if (isBuilderMode)
            return Reject("Добыча отключена в приватной строительной комнате.");

        if (!TryGetOwnedShip(runtime, playerId, controlledShipId, out Entity? ship,
                out TransformComponent? shipTransform, out ShipStructureComponent? shipStructure,
                out SectorId shipSector))
        {
            return Reject("Добыча отклонена: активный корабль не найден или не принадлежит игроку.");
        }

        // Для промышленной добычи нужен отдельный модуль; боевое оружие не подменяет mining laser.
        if (!HasModule(shipStructure.Structure, MiningLaserPrototype))
            return Reject("Добыча отклонена: на корабле нет добывающего лазерного модуля block_mining_laser.");

        if (!runtime.Entities.TryGet(command.AsteroidEntityId, out Entity? asteroidEntity)
            || asteroidEntity is null
            || !asteroidEntity.TryGetComponent<AsteroidComponent>(out AsteroidComponent? asteroid)
            || asteroid is null
            || !asteroidEntity.TryGetComponent<TransformComponent>(out TransformComponent? asteroidTransform)
            || asteroidTransform is null
            || !runtime.Sectors.TryGetSector(asteroidEntity.Id, out SectorId asteroidSector)
            || asteroidSector != shipSector)
        {
            return Reject("Добыча отклонена: астероид не найден в текущем секторе или уже удалён.");
        }

        if (!IsWithinRange(shipTransform.Position, asteroidTransform.Position, InteractionRange))
            return Reject($"Астероид вне дальности добычи ({InteractionRange:0} м).");

        if (!HasClearInteractionLineOfSight(runtime, ship, asteroidEntity,
                shipTransform.Position, asteroidTransform.Position))
        {
            return Reject("Добыча отклонена: путь к астероиду перекрыт другим кораблём, астероидом или стеной.");
        }

        if (asteroid.RemainingReserve <= 0)
        {
            SectorEntityLifecycleService.Despawn(runtime, asteroidEntity.Id);
            return Reject("Астероид истощён и удалён.");
        }

        if (!ship.TryGetComponent<ShipCargoComponent>(out ShipCargoComponent? cargo) || cargo is null)
        {
            cargo = new ShipCargoComponent();
            ship.SetComponent(cargo);
        }

        int requestedUnits = Math.Min(MiningUnitsPerCommand, cargo.FreeCapacity);
        if (requestedUnits <= 0)
            return Reject($"Грузовой отсек заполнен ({cargo.UsedCapacity}/{cargo.Capacity}).");

        int extracted = asteroid.Extract(requestedUnits);
        int acceptedUnits = cargo.AddResource(asteroid.ResourceId, extracted);
        if (acceptedUnits != extracted)
            throw new InvalidOperationException("Грузовой отсек изменился во время атомарной добычи.");

        if (acceptedUnits > 0)
            _ = runtime.Projectiles.TrySpawnMiningBeam(
                runtime, shipTransform.Position, asteroidTransform.Position);

        bool depleted = asteroid.RemainingReserve == 0;
        if (depleted)
            SectorEntityLifecycleService.Despawn(runtime, asteroidEntity.Id);

        string resourceName = asteroid.ResourceId switch
        {
            "iron_ore" => "железной руды",
            _ => asteroid.ResourceId
        };
        string message = $"Добыто {acceptedUnits} ед. {resourceName}. Трюм: {cargo.UsedCapacity}/{cargo.Capacity}."
            + (depleted
                ? " Астероид полностью истощён и удалён."
                : $" Остаток астероида: {asteroid.RemainingReserve}/{asteroid.MaximumReserve}.");

        return new SectorResourceCommandResult(acceptedUnits > 0, message);
    }

    internal static SectorResourceCommandResult ExecuteCargoTransfer(
        SectorRuntime runtime,
        Guid playerId,
        long controlledShipId,
        bool isBuilderMode,
        ClientStationCargoTransferCommand command)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(command);

        if (isBuilderMode)
            return Reject("Доставка ресурсов отключена в приватной строительной комнате.");

        if (!TryGetOwnedShip(runtime, playerId, controlledShipId, out Entity? ship,
                out TransformComponent? shipTransform, out _, out SectorId shipSector))
        {
            return Reject("Доставка отклонена: активный корабль не найден или не принадлежит игроку.");
        }

        if (!TryGetStation(runtime, command.StationEntityId, shipSector, out Entity? station,
                out StationStorageComponent? storage, out TransformComponent? stationTransform))
        {
            return Reject("Станция не найдена в текущем секторе или не поддерживает приём ресурсов.");
        }

        if (!IsWithinRange(shipTransform.Position, stationTransform.Position, InteractionRange))
            return Reject($"Станция вне дальности доставки ({InteractionRange:0} м).");

        if (!HasClearInteractionLineOfSight(
                runtime, ship, station, shipTransform.Position, stationTransform.Position))
        {
            return Reject("Доставка отклонена: путь к станции перекрыт другим кораблём, астероидом или стеной.");
        }

        if (!ship.TryGetComponent<ShipCargoComponent>(out ShipCargoComponent? cargo)
            || cargo is null
            || cargo.UsedCapacity <= 0)
        {
            return Reject("Доставка невозможна: грузовой отсек пуст.");
        }

        int delivered = 0;
        foreach (KeyValuePair<string, int> resource in cargo.Resources.ToArray())
        {
            int accepted = storage.AddResource(resource.Key, resource.Value);
            if (accepted <= 0)
                continue;

            int removed = cargo.RemoveResource(resource.Key, accepted);
            if (removed != accepted)
                throw new InvalidOperationException("Содержимое трюма изменилось во время атомарной доставки ресурсов.");

            delivered = checked(delivered + accepted);
        }

        if (delivered <= 0)
        {
            return Reject(
                $"Хранилище станции заполнено ({storage.UsedCapacity}/{storage.Capacity}); ресурсы остались в трюме.");
        }

        string message = $"Доставлено {delivered} ед. ресурсов на станцию. Трюм: {cargo.UsedCapacity}/{cargo.Capacity}. "
            + $"Хранилище: {storage.UsedCapacity}/{storage.Capacity}.";
        return new SectorResourceCommandResult(true, message, station.Id);
    }

    internal static SectorResourceCommandResult ExecuteShipRepair(
        SectorRuntime runtime,
        Guid playerId,
        long controlledShipId,
        bool isBuilderMode,
        ClientStationShipRepairCommand command)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(command);

        if (isBuilderMode)
            return Reject("Ремонт отключён в приватной строительной комнате.");

        if (!TryGetOwnedShip(runtime, playerId, controlledShipId, out Entity? ship,
                out TransformComponent? shipTransform, out ShipStructureComponent? shipStructure,
                out SectorId shipSector))
        {
            return Reject("Ремонт отклонён: активный корабль не найден или не принадлежит игроку.");
        }

        if (!TryGetStation(runtime, command.StationEntityId, shipSector, out Entity? station,
                out StationStorageComponent? storage, out TransformComponent? stationTransform))
        {
            return Reject("Станция не найдена в текущем секторе или не поддерживает ремонт.");
        }

        if (!IsWithinRange(shipTransform.Position, stationTransform.Position, InteractionRange))
            return Reject($"Станция вне дальности ремонта ({InteractionRange:0} м).");

        if (!HasClearInteractionLineOfSight(
                runtime, ship, station, shipTransform.Position, stationTransform.Position))
        {
            return Reject("Ремонт отклонён: путь к станции перекрыт другим кораблём, астероидом или стеной.");
        }

        if (!storage.Resources.TryGetValue(AsteroidComponent.DefaultResourceId, out int availableOre)
            || availableOre <= 0)
        {
            return Reject("В хранилище станции нет iron_ore для ремонта.");
        }

        // Клиент не передаёт объём восстановления или стоимость. Одна единица руды
        // позволяет восстановить до десяти единиц обычной прочности.
        int healthBudget = (int)Math.Min(int.MaxValue, (long)availableOre * HealthPerIronOre);
        ScalarBlockRepairResult repairResult = shipStructure.Structure.RepairScalarDamage(healthBudget);
        if (repairResult.RestoredHealth <= 0)
        {
            string message = repairResult.SkippedAdaptiveBlocks > 0
                ? $"Обычные блоки не повреждены. Пропущено adaptive voxel-блоков: {repairResult.SkippedAdaptiveBlocks}; их ремонт пока не поддерживается."
                : "Корабль уже исправен.";
            return Reject(message);
        }

        int oreCost = (int)(((long)repairResult.RestoredHealth + HealthPerIronOre - 1) / HealthPerIronOre);
        int removedOre = storage.RemoveResource(AsteroidComponent.DefaultResourceId, oreCost);
        if (removedOre != oreCost)
            throw new InvalidOperationException("Содержимое станционного хранилища изменилось во время атомарного ремонта.");

        int remainingOre = storage.Resources.GetValueOrDefault(AsteroidComponent.DefaultResourceId);
        string successMessage =
            $"Ремонт завершён: восстановлено {repairResult.RestoredHealth} ед. прочности в {repairResult.RepairedBlocks} блоках. "
            + $"Стоимость: {oreCost} iron_ore. Остаток хранилища: {remainingOre}/{storage.Capacity}.";
        if (repairResult.SkippedAdaptiveBlocks > 0)
            successMessage += $" Adaptive voxel-блоков пропущено: {repairResult.SkippedAdaptiveBlocks}.";

        return new SectorResourceCommandResult(true, successMessage, station.Id, ship.Id);
    }

    private static bool TryGetOwnedShip(
        SectorRuntime runtime,
        Guid playerId,
        long controlledShipId,
        out Entity? ship,
        out TransformComponent? transform,
        out ShipStructureComponent? structure,
        out SectorId sector)
    {
        ship = null;
        transform = null;
        structure = null;
        sector = default;

        if (playerId == Guid.Empty
            || controlledShipId <= 0
            || !runtime.Entities.TryGet(controlledShipId, out ship)
            || ship is null
            || !IsOwnedBy(ship, playerId)
            || !ship.TryGetComponent<TransformComponent>(out transform)
            || transform is null
            || !ship.TryGetComponent<ShipStructureComponent>(out structure)
            || structure is null
            || !runtime.Sectors.TryGetSector(ship.Id, out sector))
        {
            return false;
        }

        return true;
    }

    private static bool TryGetStation(
        SectorRuntime runtime,
        long stationEntityId,
        SectorId expectedSector,
        out Entity? station,
        out StationStorageComponent? storage,
        out TransformComponent? transform)
    {
        station = null;
        storage = null;
        transform = null;

        if (stationEntityId <= 0
            || !runtime.Entities.TryGet(stationEntityId, out station)
            || station is null
            || !string.Equals(station.PrototypeId, MiningStationPrototype, StringComparison.Ordinal)
            || !station.TryGetComponent<StationStorageComponent>(out storage)
            || storage is null
            || !station.TryGetComponent<TransformComponent>(out transform)
            || transform is null
            || !runtime.Sectors.TryGetSector(station.Id, out SectorId stationSector)
            || stationSector != expectedSector)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Проверяет прямую видимость цели добычи на сервере. Использует те же выпуклые
    /// hit-shapes и raycast корабельной структуры, что и боевая симуляция.
    /// Собственный корабль и выбранный астероид исключаются; более ранний hit блокирует добычу.
    /// </summary>
    private static bool HasClearInteractionLineOfSight(
        SectorRuntime runtime,
        Entity sourceShip,
        Entity targetEntity,
        Vector3 origin,
        Vector3 target)
    {
        Vector3 displacement = target - origin;
        float distance = displacement.Length();
        if (!IsFinite(origin) || !IsFinite(target)
            || !float.IsFinite(distance) || distance < 1e-4f)
        {
            return false;
        }

        Vector3 direction = displacement / distance;
        // Не включаем собственную оболочку цели в occlusion query, но проверяем весь подход к ней.
        float maximumDistance = Math.Max(0f, distance - 0.1f);
        if (maximumDistance <= 1e-4f)
            return true;

        if (runtime.TryRaycastStaticObstacle(origin, direction, maximumDistance, out _))
            return false;

        var dynamicColliders = new List<Entity>();
        runtime.Entities.Query<TransformComponent, DynamicColliderComponent>(dynamicColliders);
        foreach (Entity candidate in dynamicColliders)
        {
            if (candidate.Id == sourceShip.Id
                || candidate.Id == targetEntity.Id
                || !runtime.Sectors.TryGetSector(candidate.Id, out SectorId candidateSector)
                || candidateSector != runtime.Id
                || !candidate.TryGetComponent<TransformComponent>(out TransformComponent? transform)
                || transform is null
                || !candidate.TryGetComponent<DynamicColliderComponent>(out DynamicColliderComponent? collider)
                || collider is null)
            {
                continue;
            }

            float rotationLength = transform.Rotation.LengthSquared();
            if (!IsFinite(transform.Position)
                || !IsFinite(transform.Rotation)
                || !float.IsFinite(rotationLength)
                || rotationLength < 1e-12f)
            {
                continue;
            }

            foreach (DynamicColliderShape shape in collider.Colliders)
            {
                BlockInstanceGeometry worldGeometry = ToWorldGeometry(transform, shape.Geometry);
                if (shape.Shape.TryRaycast(
                        worldGeometry,
                        origin,
                        direction,
                        maximumDistance,
                        out float hitDistance,
                        out _)
                    && float.IsFinite(hitDistance)
                    && hitDistance >= 0f
                    && hitDistance < maximumDistance - 0.05f)
                {
                    return false;
                }
            }
        }

        // Другие корабли не имеют DynamicColliderComponent: проверяем их авторитетную block geometry.
        var shipBuffer = new List<Entity>();
        runtime.Entities.Query<TransformComponent, ShipStructureComponent>(shipBuffer);
        foreach (Entity candidate in shipBuffer)
        {
            if (candidate.Id == sourceShip.Id
                || candidate.Id == targetEntity.Id
                || !runtime.Sectors.TryGetSector(candidate.Id, out SectorId candidateSector)
                || candidateSector != runtime.Id
                || !candidate.TryGetComponent<TransformComponent>(out TransformComponent? transform)
                || transform is null
                || !candidate.TryGetComponent<ShipStructureComponent>(out ShipStructureComponent? shipStructure)
                || shipStructure is null
                || shipStructure.Structure.IsDestroyed)
            {
                continue;
            }

            Matrix4x4 targetWorld =
                Matrix4x4.CreateScale(transform.Scale)
                * Matrix4x4.CreateFromQuaternion(transform.Rotation)
                * Matrix4x4.CreateTranslation(transform.Position);
            if (!Matrix4x4.Invert(targetWorld, out Matrix4x4 inverseTargetWorld))
                continue;

            Vector3 localOrigin = Vector3.Transform(origin, inverseTargetWorld);
            Vector3 localDirectionRaw = Vector3.TransformNormal(direction, inverseTargetWorld);
            float localDirectionLength = localDirectionRaw.Length();
            if (!IsFinite(localOrigin)
                || !IsFinite(localDirectionRaw)
                || !float.IsFinite(localDirectionLength)
                || localDirectionLength < 1e-8f)
            {
                continue;
            }

            Vector3 localDirection = localDirectionRaw / localDirectionLength;
            float localReach = maximumDistance * localDirectionLength;
            if (!shipStructure.Structure.Raycast(
                    localOrigin, localDirection, localReach, out BlockRaycastHit hit))
            {
                continue;
            }

            Vector3 gridCenter = new(
                shipStructure.Structure.Grid.SizeX * 0.5f,
                shipStructure.Structure.Grid.SizeY * 0.5f,
                shipStructure.Structure.Grid.SizeZ * 0.5f);
            Vector3 worldHitPoint = Vector3.Transform(hit.Point - gridCenter, targetWorld);
            float hitDistance = Vector3.Distance(origin, worldHitPoint);
            if (float.IsFinite(hitDistance) && hitDistance < maximumDistance - 0.05f)
                return false;
        }

        return true;
    }

    private static BlockInstanceGeometry ToWorldGeometry(
        TransformComponent transform,
        BlockInstanceGeometry localGeometry)
    {
        Quaternion entityRotation = Quaternion.Normalize(transform.Rotation);
        Vector3 center = transform.Position
            + Vector3.Transform(localGeometry.Center, entityRotation);
        Quaternion orientation = Quaternion.Normalize(
            Quaternion.Multiply(entityRotation, localGeometry.Orientation));
        return new BlockInstanceGeometry(center, localGeometry.Dimensions, orientation);
    }

    private static bool IsOwnedBy(Entity entity, Guid playerId) =>
        entity.TryGetComponent<ShipOwnershipComponent>(out ShipOwnershipComponent? ownership)
        && ownership is not null
        && ownership.OwnerPlayerId == playerId;

    private static bool IsWithinRange(Vector3 first, Vector3 second, float range) =>
        IsFinite(first)
        && IsFinite(second)
        && Vector3.DistanceSquared(first, second) <= range * range;

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsFinite(Quaternion value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y)
        && float.IsFinite(value.Z) && float.IsFinite(value.W);

    private static bool HasModule(BlockStructure structure, string prototypeId)
    {
        if (!structure.Registry.TryGet(prototypeId, out BlockDefinition module))
            return false;

        for (int z = 0; z < structure.Grid.SizeZ; z++)
        for (int y = 0; y < structure.Grid.SizeY; y++)
        for (int x = 0; x < structure.Grid.SizeX; x++)
        {
            if (structure.Grid.GetBlock(x, y, z).Id == module.Id)
                return true;
        }

        return structure.EnumerateSpatialBlocks().Any(block => block.Block.Id == module.Id);
    }

    private static SectorResourceCommandResult Reject(string message) =>
        new(false, message);
}
