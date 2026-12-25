using Engine.Entities;
using GameShared.Components;
using GameShared.World;

namespace Starforge.Server.World;

/// <summary>
/// Единственная точка изменения sector membership для production world entities.
/// EntityManager управляет существованием ECS-объекта, SectorManager — его логическим сектором;
/// операции связывают оба состояния и откатывают частичное создание/перенос при ошибке.
/// Вызывающая сторона обеспечивает server simulation lock.
/// </summary>
public static class SectorEntityLifecycleService
{
    /// <summary>
    /// Создаёт сущность из прототипа, применяет runtime-настройку и регистрирует её в секторе.
    /// При любой ошибке частично созданная сущность удаляется из обоих индексов.
    /// </summary>
    public static Entity Spawn(
        SectorRuntime runtime,
        string prototypeId,
        Action<Entity>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentException.ThrowIfNullOrWhiteSpace(prototypeId);

        Entity entity = runtime.Entities.Spawn(prototypeId);
        try
        {
            configure?.Invoke(entity);
            runtime.Sectors.Register(entity, runtime.Id);
            return entity;
        }
        catch
        {
            runtime.Sectors.RemoveEntity(entity.Id);
            runtime.Entities.Remove(entity.Id);
            throw;
        }
    }

    /// <summary>Регистрирует существующую ECS-сущность в секторном индексе её runtime.</summary>
    public static void RegisterExisting(SectorRuntime runtime, Entity entity)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(entity);

        if (!runtime.Entities.TryGet(entity.Id, out Entity? registered)
            || !ReferenceEquals(registered, entity))
        {
            throw new InvalidOperationException(
                $"Нельзя зарегистрировать сущность {entity.Id}: она не принадлежит runtime сектора {runtime.Id}.");
        }

        runtime.Sectors.Register(entity, runtime.Id);
    }

    /// <summary>
    /// Удаляет ECS-сущность и её секторное членство. Также очищает устаревшую запись индекса,
    /// если сущность уже была удалена другим путём.
    /// </summary>
    public static bool Despawn(SectorRuntime runtime, long entityId)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (entityId <= 0)
            throw new ArgumentOutOfRangeException(nameof(entityId));

        bool exists = runtime.Entities.TryGet(entityId, out _);
        runtime.Sectors.RemoveEntity(entityId);
        return exists && runtime.Entities.Remove(entityId);
    }

    /// <summary>
    /// Переносит ту же ECS-сущность в другой сектор. EntityId и компоненты сохраняются,
    /// а membership и SectorComponent.Id обновляются как единая операция.
    /// </summary>
    public static bool TryTransfer(
        SectorRuntime source,
        SectorRuntime destination,
        long entityId)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (entityId <= 0)
            throw new ArgumentOutOfRangeException(nameof(entityId));
        if (ReferenceEquals(source, destination))
            return false;

        if (!source.Entities.TryGet(entityId, out Entity? entity) || entity is null
            || !source.Sectors.TryGetSector(entityId, out SectorId sourceSector)
            || sourceSector != source.Id
            || !entity.TryGetComponent<SectorComponent>(out SectorComponent? sectorComponent)
            || sectorComponent is null
            || sectorComponent.Id != source.Id
            || !entity.HasComponent<TransformComponent>())
        {
            return false;
        }

        if (!source.Entities.TryTransferTo(destination.Entities, entityId))
            return false;

        source.Sectors.RemoveEntity(entityId);
        try
        {
            destination.Sectors.Register(entity, destination.Id);
            return true;
        }
        catch (Exception registrationException)
        {
            destination.Sectors.RemoveEntity(entityId);
            if (!destination.Entities.TryTransferTo(source.Entities, entityId))
            {
                throw new InvalidOperationException(
                    $"Не удалось откатить перенос сущности {entityId} из сектора {destination.Id} после ошибки регистрации.",
                    registrationException);
            }

            source.Sectors.Register(entity, source.Id);
            throw;
        }
    }
}
