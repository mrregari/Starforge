using Engine.Prototypes;

namespace Engine.Entities;

/// <summary>
/// Хранит сущности одного игрового мира и управляет их жизненным циклом.
/// Операции рассчитаны на поток симуляции; синхронизацию между потоками обеспечивает вызывающая сторона.
/// </summary>
public sealed class EntityManager(EntityFactory factory)
{
    private readonly Dictionary<long, Entity> _entities = [];
    private readonly List<Entity> _pendingSpawns = [];
    private readonly HashSet<long> _pendingSpawnIds = [];
    private readonly HashSet<long> _pendingRemovals = [];
    private int _pendingExistingRemovalCount;
    private bool _isUpdating;

    private readonly EntityFactory _factory =
        factory ?? throw new ArgumentNullException(nameof(factory));

    /// <summary>Количество активных сущностей (без ожидающих удаления).</summary>
    public int Count => _entities.Count - _pendingExistingRemovalCount;

    /// <summary>Активные сущности. Отложенные удаления не включаются.</summary>
    public IEnumerable<Entity> All
    {
        get
        {
            foreach (Entity entity in _entities.Values)
            {
                if (!_pendingRemovals.Contains(entity.Id))
                    yield return entity;
            }
        }
    }

    /// <summary>Создаёт сущность по прототипу и добавляет её в этот мир.</summary>
    public Entity Spawn(string prototypeId)
    {
        Entity entity = _factory.Create(prototypeId);
        if (_entities.ContainsKey(entity.Id) || _pendingSpawnIds.Contains(entity.Id))
            throw new InvalidOperationException($"Сущность с идентификатором {entity.Id} уже существует в этом мире.");

        if (_isUpdating)
        {
            _pendingSpawnIds.Add(entity.Id);
            _pendingSpawns.Add(entity);
        }
        else
        {
            _entities.Add(entity.Id, entity);
        }

        return entity;
    }

    /// <summary>Возвращает сущность по идентификатору или false, если она не существует в этом мире.</summary>
    public bool TryGet(long entityId, out Entity? entity)
    {
        if (_pendingRemovals.Contains(entityId))
        {
            entity = null;
            return false;
        }

        return _entities.TryGetValue(entityId, out entity);
    }

    /// <summary>Возвращает сущность по идентификатору.</summary>
    public Entity Get(long entityId) =>
        TryGet(entityId, out Entity? entity)
            ? entity!
            : throw new KeyNotFoundException($"Сущность {entityId} не найдена в этом мире.");

    /// <summary>Перебирает сущности, содержащие указанный компонент.</summary>
    public IEnumerable<Entity> Query<TComponent>() where TComponent : class, IComponent
    {
        foreach (Entity entity in _entities.Values)
        {
            if (!_pendingRemovals.Contains(entity.Id) && entity.HasComponent<TComponent>())
                yield return entity;
        }
    }

    /// <summary>
    /// Заполняет переиспользуемый список сущностями, содержащими оба указанных компонента.
    /// В отличие от IEnumerable-варианта не создаёт yield-enumerator на каждом вызове.
    /// </summary>
    public void Query<TFirst, TSecond>(List<Entity> destination)
        where TFirst : class, IComponent
        where TSecond : class, IComponent
    {
        ArgumentNullException.ThrowIfNull(destination);
        destination.Clear();

        foreach (Entity entity in _entities.Values)
        {
            if (!_pendingRemovals.Contains(entity.Id)
                && entity.HasComponent<TFirst>()
                && entity.HasComponent<TSecond>())
            {
                destination.Add(entity);
            }
        }
    }

    /// <summary>Перебирает сущности, содержащие оба указанных компонента.</summary>
    public IEnumerable<Entity> Query<TFirst, TSecond>()
        where TFirst : class, IComponent
        where TSecond : class, IComponent
    {
        foreach (Entity entity in _entities.Values)
        {
            if (!_pendingRemovals.Contains(entity.Id)
                && entity.HasComponent<TFirst>()
                && entity.HasComponent<TSecond>())
            {
                yield return entity;
            }
        }
    }

    /// <summary>
    /// Удаляет сущность. Во время шага симуляции удаление откладывается до его завершения,
    /// чтобы системы могли безопасно изменять состав мира во время Query.
    /// </summary>
    public bool Remove(long entityId)
    {
        bool existsInWorld = _entities.ContainsKey(entityId);
        bool exists = existsInWorld || _pendingSpawnIds.Contains(entityId);
        if (!exists || !_pendingRemovals.Add(entityId))
            return false;

        if (existsInWorld)
            _pendingExistingRemovalCount++;

        if (!_isUpdating)
            ApplyPendingChanges();

        return true;
    }

    /// <summary>
    /// Переносит существующую сущность в другой EntityManager без пересоздания:
    /// сохраняются EntityId и все компоненты. Операция допустима только между мирами
    /// с одной EntityFactory и вне шага симуляции обоих миров.
    /// </summary>
    public bool TryTransferTo(EntityManager destination, long entityId)
    {
        ArgumentNullException.ThrowIfNull(destination);

        if (ReferenceEquals(this, destination))
            return false;

        if (!ReferenceEquals(_factory, destination._factory))
            throw new InvalidOperationException("Перенос между EntityManager разрешён только при общей EntityFactory.");

        if (_isUpdating || destination._isUpdating)
            throw new InvalidOperationException("Нельзя переносить сущность во время шага симуляции.");

        if (!_entities.TryGetValue(entityId, out Entity? entity)
            || _pendingRemovals.Contains(entityId)
            || destination._entities.ContainsKey(entityId)
            || destination._pendingSpawnIds.Contains(entityId)
            || destination._pendingRemovals.Contains(entityId))
        {
            return false;
        }

        if (!_entities.Remove(entityId))
            return false;

        destination._entities.Add(entityId, entity);
        return true;
    }

    /// <summary>Создаёт сущность с сохранённым ID и добавляет её в этот мир.</summary>
    public Entity Restore(string prototypeId, long entityId, string name)
    {
        if (_isUpdating)
            throw new InvalidOperationException("Нельзя восстанавливать сущности во время шага симуляции.");
        if (entityId <= 0)
            throw new ArgumentOutOfRangeException(nameof(entityId));
        if (_entities.ContainsKey(entityId) || _pendingSpawnIds.Contains(entityId))
            throw new InvalidOperationException($"Сущность с идентификатором {entityId} уже существует в этом мире.");

        Entity entity = _factory.CreateRestored(entityId, prototypeId, name);
        _entities.Add(entityId, entity);
        return entity;
    }

    /// <summary>Удаляет все сущности из мира. Во время шага симуляции вызов запрещён.</summary>
    public void Clear()
    {
        if (_isUpdating)
            throw new InvalidOperationException("Нельзя очищать EntityManager во время шага симуляции.");

        _entities.Clear();
        _pendingSpawns.Clear();
        _pendingSpawnIds.Clear();
        _pendingRemovals.Clear();
        _pendingExistingRemovalCount = 0;
    }

    internal void BeginSimulationStep()
    {
        if (_isUpdating)
            throw new InvalidOperationException("Шаг симуляции EntityManager уже выполняется.");

        _isUpdating = true;
    }

    internal void EndSimulationStep()
    {
        if (!_isUpdating)
            throw new InvalidOperationException("Шаг симуляции EntityManager не был запущен.");

        try
        {
            ApplyPendingChanges();
        }
        finally
        {
            _isUpdating = false;
        }
    }

    private void ApplyPendingChanges()
    {
        foreach (Entity entity in _pendingSpawns)
        {
            _entities.TryAdd(entity.Id, entity);
            _pendingSpawnIds.Remove(entity.Id);
        }

        _pendingSpawns.Clear();

        foreach (long entityId in _pendingRemovals)
            _entities.Remove(entityId);

        _pendingRemovals.Clear();
        _pendingExistingRemovalCount = 0;
    }
}
