using Engine.Prototypes;

namespace Engine.Entities;

/// <summary>
/// Хранит сущности одного игрового мира и управляет их жизненным циклом.
/// Операции рассчитаны на поток симуляции; синхронизацию между потоками обеспечивает вызывающая сторона.
/// </summary>
public sealed class EntityManager(EntityFactory factory)
{
    private readonly Dictionary<long, Entity> _entities = [];

    private readonly EntityFactory _factory =
        factory ?? throw new ArgumentNullException(nameof(factory));

    /// <summary>Количество активных сущностей.</summary>
    public int Count => _entities.Count;

    /// <summary>Активные сущности. Коллекцию нельзя изменять через это свойство.</summary>
    public IEnumerable<Entity> All => _entities.Values;

    /// <summary>Создаёт сущность по прототипу и добавляет её в этот мир.</summary>
    public Entity Spawn(string prototypeId)
    {
        Entity entity = _factory.Create(prototypeId);
        if (!_entities.TryAdd(entity.Id, entity))
            throw new InvalidOperationException($"Сущность с идентификатором {entity.Id} уже существует в этом мире.");

        return entity;
    }

    /// <summary>Возвращает сущность по идентификатору или false, если она не существует в этом мире.</summary>
    public bool TryGet(long entityId, out Entity? entity) =>
        _entities.TryGetValue(entityId, out entity);

    /// <summary>Возвращает сущность по идентификатору.</summary>
    public Entity Get(long entityId) =>
        _entities.TryGetValue(entityId, out Entity? entity)
            ? entity
            : throw new KeyNotFoundException($"Сущность {entityId} не найдена в этом мире.");

    /// <summary>Перебирает сущности, содержащие указанный компонент.</summary>
    public IEnumerable<Entity> Query<TComponent>() where TComponent : class, IComponent
    {
        foreach (Entity entity in _entities.Values)
        {
            if (entity.HasComponent<TComponent>())
                yield return entity;
        }
    }

    /// <summary>Перебирает сущности, содержащие оба указанных компонента.</summary>
    public IEnumerable<Entity> Query<TFirst, TSecond>()
        where TFirst : class, IComponent
        where TSecond : class, IComponent
    {
        foreach (Entity entity in _entities.Values)
        {
            if (entity.HasComponent<TFirst>() && entity.HasComponent<TSecond>())
                yield return entity;
        }
    }

    /// <summary>Удаляет сущность из мира. Возвращает false, если такой сущности нет.</summary>
    public bool Remove(long entityId) => _entities.Remove(entityId);

    /// <summary>Удаляет все сущности из мира.</summary>
    public void Clear() => _entities.Clear();
}
