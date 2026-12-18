using Engine.Entities;
using GameShared.Components;

namespace GameShared.World;

/// <summary>
/// Серверный индекс сущностей по секторам. Обновляется после шага симуляции,
/// поэтому пересечение границы сектора отражается в следующей репликации.
/// Вызывающая сторона отвечает за синхронизацию доступа.
/// </summary>
public sealed class SectorManager
{
    private readonly Dictionary<SectorCoordinates, HashSet<long>> _entitiesBySector = [];
    private readonly Dictionary<long, SectorCoordinates> _entitySectors = [];
    private readonly List<long> _staleEntityIds = [];

    public int SectorCount => _entitiesBySector.Count;
    public int TrackedEntityCount => _entitySectors.Count;

    /// <summary>Регистрирует сущность и определяет её сектор по текущей мировой позиции.</summary>
    public void Register(Entity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (!entity.TryGetComponent<TransformComponent>(out TransformComponent? transform)
            || transform is null)
        {
            throw new InvalidOperationException(
                $"Сущность {entity.Id} должна иметь TransformComponent для регистрации в секторе.");
        }

        if (!entity.TryGetComponent<SectorComponent>(out SectorComponent? sector) || sector is null)
        {
            sector = new SectorComponent();
            entity.SetComponent(sector);
        }

        SetMembership(entity.Id, sector, SectorCoordinates.FromWorldPosition(transform.Position));
    }

    /// <summary>Пересчитывает принадлежность после движения и удаляет исчезнувшие сущности.</summary>
    public void Update(EntityManager entities)
    {
        ArgumentNullException.ThrowIfNull(entities);

        _staleEntityIds.Clear();
        foreach (long entityId in _entitySectors.Keys)
        {
            if (!entities.TryGet(entityId, out Entity? entity)
                || entity is null
                || !entity.HasComponent<TransformComponent>())
            {
                _staleEntityIds.Add(entityId);
            }
        }

        foreach (long entityId in _staleEntityIds)
            RemoveEntity(entityId);

        foreach (Entity entity in entities.Query<TransformComponent>())
        {
            TransformComponent transform = entity.GetComponent<TransformComponent>();
            if (!entity.TryGetComponent<SectorComponent>(out SectorComponent? sector) || sector is null)
            {
                sector = new SectorComponent();
                entity.SetComponent(sector);
            }

            SectorCoordinates target = SectorCoordinates.FromWorldPosition(transform.Position);

            if (!_entitySectors.TryGetValue(entity.Id, out SectorCoordinates current)
                || current != target)
            {
                SetMembership(entity.Id, sector, target);
            }
        }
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
