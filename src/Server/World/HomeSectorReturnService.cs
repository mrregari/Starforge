using System.Numerics;
using Engine.Entities;
using GameShared.Components;
using GameShared.World;

namespace Starforge.Server.World;

/// <summary>
/// Временно возвращает опубликованный корабль владельца в домашний сектор,
/// где доступна тестовая площадка и включена статическая collision response.
/// </summary>
public static class HomeSectorReturnService
{
    public static SectorRuntime ReturnToHome(
        SectorRuntimeManager runtimes,
        SectorRuntime currentRuntime,
        Entity ship,
        Vector3 spawnPosition)
    {
        ArgumentNullException.ThrowIfNull(runtimes);
        ArgumentNullException.ThrowIfNull(currentRuntime);
        ArgumentNullException.ThrowIfNull(ship);

        if (!IsFinite(spawnPosition))
            throw new ArgumentOutOfRangeException(nameof(spawnPosition));

        if (!runtimes.TryGet(currentRuntime.Id, out SectorRuntime? registered)
            || !ReferenceEquals(currentRuntime, registered))
        {
            throw new InvalidOperationException("Исходный SectorRuntime не принадлежит менеджеру секторов.");
        }

        if (!currentRuntime.Entities.TryGet(ship.Id, out Entity? registeredShip)
            || !ReferenceEquals(ship, registeredShip)
            || !currentRuntime.Sectors.TryGetSector(ship.Id, out SectorId currentSectorId)
            || currentSectorId != currentRuntime.Id)
        {
            throw new InvalidOperationException("Корабль не зарегистрирован в указанном исходном секторе.");
        }

        SectorRuntime homeRuntime = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
        if (!ReferenceEquals(currentRuntime, homeRuntime))
        {
            // EntityId и компоненты сохраняются: переносим ту же авторитетную сущность,
            // а не создаём вторую копию корабля с новым владельцем или ShipId.
            if (!currentRuntime.Entities.TryTransferTo(homeRuntime.Entities, ship.Id))
                throw new InvalidOperationException("Не удалось перенести корабль в домашний EntityManager.");

            currentRuntime.Sectors.RemoveEntity(ship.Id);
            homeRuntime.Sectors.Register(ship, GalaxyRegistry.HomeSectorId);
        }

        TransformComponent transform = ship.GetComponent<TransformComponent>();
        transform.Position = spawnPosition;
        transform.Rotation = Quaternion.Identity;

        if (ship.TryGetComponent<PhysicsComponent>(out PhysicsComponent? physics)
            && physics is not null)
        {
            physics.LinearVelocity = Vector3.Zero;
            physics.AngularVelocity = Vector3.Zero;
        }

        if (ship.TryGetComponent<ShipControlComponent>(out ShipControlComponent? control)
            && control is not null)
        {
            control.SetInput(ShipControlState.Neutral);
        }

        return homeRuntime;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
