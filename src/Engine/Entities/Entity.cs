namespace Engine.Entities;

/// <summary>Игровая сущность: идентификатор, имя, исходный прототип и набор компонентов.</summary>
public sealed class Entity
{
    private readonly Dictionary<Type, IComponent> _components = [];

    internal Entity(long id, string prototypeId, string name)
    {
        Id = id;
        PrototypeId = prototypeId;
        Name = name;
    }

    public long Id { get; }
    public string PrototypeId { get; }
    public string Name { get; set; }
    public IEnumerable<IComponent> Components => _components.Values;

    /// <summary>Добавляет компонент. Повторный компонент того же типа считается ошибкой.</summary>
    public void AddComponent(IComponent component)
    {
        ArgumentNullException.ThrowIfNull(component);
        Type componentType = component.GetType();
        if (!_components.TryAdd(componentType, component))
            throw new InvalidOperationException($"Сущность {Id} уже содержит компонент {componentType.Name}.");
    }

    /// <summary>Заменяет компонент того же типа или добавляет его, если такого ещё нет.</summary>
    public void SetComponent(IComponent component)
    {
        ArgumentNullException.ThrowIfNull(component);
        _components[component.GetType()] = component;
    }

    public bool HasComponent<TComponent>() where TComponent : class, IComponent =>
        _components.ContainsKey(typeof(TComponent));

    public bool TryGetComponent<TComponent>(out TComponent? component) where TComponent : class, IComponent
    {
        if (_components.TryGetValue(typeof(TComponent), out var value))
        {
            component = (TComponent)value;
            return true;
        }

        component = null;
        return false;
    }

    public TComponent GetComponent<TComponent>() where TComponent : class, IComponent =>
        TryGetComponent<TComponent>(out var component)
            ? component!
            : throw new KeyNotFoundException($"Сущность {Id} не содержит компонент {typeof(TComponent).Name}.");

    public bool RemoveComponent<TComponent>() where TComponent : class, IComponent =>
        _components.Remove(typeof(TComponent));
}
