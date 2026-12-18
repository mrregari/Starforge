using Engine.Entities;
using GameShared.Components;

namespace GameShared.World;

/// <summary>
/// Серверный индекс ECS-сущностей по логическим секторам галактики.
/// Позиция Transform относится к локальному пространству сектора и не меняет членство автоматически.
/// Перемещение между секторами выполняется только явной серверной операцией.
/// Вызывающая сторона отвечает за синхронизацию доступа.
/// </summary>
public sealed class SectorManager
{
    private readonly Dictionary<SectorCoordinates, HashSet<long>> _entitiesBySector = [];
    private readonly Dictionary<long, SectorCoordinates> _entitySectors = [];
    private readonly List<long> _staleEntityIds = [];

    public int SectorCount => _entitiesBySector.Count;
    public int TrackedEntityCount => _entitySectors.Count;

    /// <summary>Регистрирует сущность в секторе, указанном в SectorComponent, либо в начальном секторе.</summary>
    public void Register(Entity entity) =>
        Register(
            entity,
            entity.TryGetComponent<SectorComponent>(out SectorComponent? existing) && existing is not null
                ? existing.Coordinates
                : default);

    /// <summary>Регистрирует сущность в явно заданном секторе галактики.</summary>
    public void Register(Entity entity, SectorCoordinates coordinates)
    {
        ArgumentNullException.ThrowIfNull(entity);
        EnsureHasTransform(entity);

        if (!entity.TryGetComponent<SectorComponent>(out SectorComponent? sector) || sector is null)
        {
            sector = new SectorComponent(coordinates);
            entity.SetComponent(sector);
        }

        SetMembership(entity.Id, sector, coordinates);
    }

    /// <summary>
    /// Переносит сущность в другой логический сектор, не меняя локальную позицию, вращение или скорость.
    /// Для гейта/гиперпрыжка это базовая операция смены interest group.
    /// </summary>
    public bool TryMoveToSector(Entity entity, SectorCoordinates target)
    {
        ArgumentNullException.ThrowIfNull(entity);

        if (!_entitySectors.ContainsKey(entity.Id)
            || !entity.TryGetComponent<SectorComponent>(out SectorComponent? sector)
            || sector is null)
        {
            return false;
        }

        EnsureHasTransform(entity);
        SetMembership(entity.Id, sector, target);
        return true;
    }

    /// <summary>
    /// Удаляет из индекса исчезнувшие сущности.
    /// Намеренно не сканирует Transform и не меняет сектор при перемещении внутри локального пространства.
    /// </summary>
    public void Update(EntityManager entities)
    {
        ArgumentNullException.ThrowIfNull(entities);

        _staleEntityIds.Clear();
        foreach (long entityId in _entitySectors.Keys)
        {
            if (!entities.TryGet(entityId, out Entity? entity)
                || entity is null
                || !entity.HasComponent<TransformComponent>()
                || !entity.HasComponent<SectorComponent>())
            {
                _staleEntityIds.Add(entityId);
            }
        }

        foreach (long entityId in _staleEntityIds)
            RemoveEntity(entityId);
    }

    public bool TryGetSector(long entityId, out SectorCoordinates sector) =>
        _entitySectors.TryGetValue(entityId, out sector);

    /// <summary>Возвращает идентификаторы сущностей только указанного сектора.</summary>
    public IReadOnlyCollection<long> GetEntityIds(SectorCoordinates sector) =>
        _entitiesBySector.TryGetValue(sector, out HashSet<long>? entityIds)
            ? entityIds
            : Array.Empty<long>();

    public void RemoveEntity(long entityId)
    {
        if (!_entitySectors.Remove(entityId, out SectorCoordinates previous))
            return;

        if (!_entitiesBySector.TryGetValue(previous, out HashSet<long>? entityIds))
            return;

        entityIds.Remove(entityId);
        if (entityIds.Count == 0)
            _entitiesBySector.Remove(previous);
    }

    private static void EnsureHasTransform(Entity entity)
    {
        if (!entity.HasComponent<TransformComponent>())
        {
            throw new InvalidOperationException(
                $"Сущность {entity.Id} должна иметь TransformComponent для регистрации в секторе.");
        }
    }

    private void SetMembership(long entityId, SectorComponent component, SectorCoordinates target)
    {
        if (_entitySectors.TryGetValue(entityId, out SectorCoordinates current))
        {
            if (current == target)
            {
                component.Coordinates = target;
                return;
            }

            RemoveEntity(entityId);
        }

        if (!_entitiesBySector.TryGetValue(target, out HashSet<long>? entityIds))
        {
            entityIds = [];
            _entitiesBySector.Add(target, entityIds);
        }

        entityIds.Add(entityId);
        _entitySectors[entityId] = target;
        component.Coordinates = target;
    }
}
