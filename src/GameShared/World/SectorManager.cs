using Engine.Entities;
using GameShared.Components;

namespace GameShared.World;

/// <summary>
/// Серверный индекс ECS-сущностей по постоянным ID секторов галактики.
/// Transform относится к локальному пространству сектора и не меняет членство автоматически.
/// Проверку существования целевого SectorId выполняет GalaxyRegistry до вызова TryMoveToSector.
/// Вызывающая сторона отвечает за синхронизацию доступа.
/// </summary>
public sealed class SectorManager
{
    private readonly Dictionary<SectorId, HashSet<long>> _entitiesBySector = [];
    private readonly Dictionary<long, SectorId> _entitySectors = [];
    private readonly Dictionary<Guid, long> _entitiesByPersistentId = [];
    private readonly Dictionary<long, Guid> _persistentIdsByEntity = [];
    private readonly List<long> _staleEntityIds = [];

    public int SectorCount => _entitiesBySector.Count;
    public int TrackedEntityCount => _entitySectors.Count;

    /// <summary>Регистрирует сущность в явно заданном постоянном секторе.</summary>
    public void Register(Entity entity, SectorId sectorId)
    {
        ArgumentNullException.ThrowIfNull(entity);
        EnsureHasTransform(entity);
        if (!sectorId.IsValid)
            throw new ArgumentException("Для регистрации требуется корректный SectorId.", nameof(sectorId));

        if (!entity.TryGetComponent<PersistentEntityIdComponent>(out PersistentEntityIdComponent? persistentId)
            || persistentId is null)
        {
            persistentId = new PersistentEntityIdComponent(Guid.NewGuid());
            entity.SetComponent(persistentId);
        }

        EnsurePersistentIdAvailable(entity.Id, persistentId.Value);

        if (!entity.TryGetComponent<SectorComponent>(out SectorComponent? sector) || sector is null)
        {
            sector = new SectorComponent(sectorId);
            entity.SetComponent(sector);
        }

        SetMembership(entity.Id, sector, sectorId);
        _entitiesByPersistentId[persistentId.Value] = entity.Id;
        _persistentIdsByEntity[entity.Id] = persistentId.Value;
    }

    /// <summary>
    /// Переносит сущность в другой логический сектор без изменения локального Transform,
    /// вращения и скорости. Наличие сектора в GalaxyRegistry проверяет серверный обработчик.
    /// </summary>
    public bool TryMoveToSector(Entity entity, SectorId target)
    {
        ArgumentNullException.ThrowIfNull(entity);

        if (!target.IsValid
            || !_entitySectors.ContainsKey(entity.Id)
            || !entity.TryGetComponent<SectorComponent>(out SectorComponent? sector)
            || sector is null)
        {
            return false;
        }

        EnsureHasTransform(entity);
        Register(entity, target);
        return true;
    }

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

    public bool TryGetSector(long entityId, out SectorId sector) =>
        _entitySectors.TryGetValue(entityId, out sector);

    public IReadOnlyCollection<long> GetEntityIds(SectorId sector) =>
        _entitiesBySector.TryGetValue(sector, out HashSet<long>? entityIds)
            ? entityIds
            : Array.Empty<long>();

    public void RemoveEntity(long entityId)
    {
        if (_persistentIdsByEntity.Remove(entityId, out Guid persistentId)
            && _entitiesByPersistentId.TryGetValue(persistentId, out long registeredEntityId)
            && registeredEntityId == entityId)
        {
            _entitiesByPersistentId.Remove(persistentId);
        }

        if (!_entitySectors.Remove(entityId, out SectorId previous))
            return;

        if (!_entitiesBySector.TryGetValue(previous, out HashSet<long>? entityIds))
            return;

        entityIds.Remove(entityId);
        if (entityIds.Count == 0)
            _entitiesBySector.Remove(previous);
    }

    private void EnsurePersistentIdAvailable(long entityId, Guid persistentId)
    {
        if (persistentId == Guid.Empty)
            throw new InvalidOperationException($"Сущность {entityId} содержит пустой PersistentEntityId.");

        if (_persistentIdsByEntity.TryGetValue(entityId, out Guid currentId)
            && currentId != persistentId)
        {
            throw new InvalidOperationException(
                $"PersistentEntityId сущности {entityId} нельзя изменить после секторной регистрации.");
        }

        if (_entitiesByPersistentId.TryGetValue(persistentId, out long registeredEntityId)
            && registeredEntityId != entityId)
        {
            throw new InvalidOperationException(
                $"PersistentEntityId {persistentId} уже принадлежит сущности {registeredEntityId}.");
        }
    }

    private static void EnsureHasTransform(Entity entity)
    {
        if (!entity.HasComponent<TransformComponent>())
            throw new InvalidOperationException(
                $"Сущность {entity.Id} должна иметь TransformComponent для регистрации в секторе.");
    }

    private void SetMembership(long entityId, SectorComponent component, SectorId target)
    {
        if (_entitySectors.TryGetValue(entityId, out SectorId current))
        {
            if (current == target)
            {
                component.Id = target;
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
        component.Id = target;
    }
}
