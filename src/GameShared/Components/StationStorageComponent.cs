using Engine.Entities;

namespace GameShared.Components;

/// <summary>Авторитетное хранилище ресурсов стационарного объекта.</summary>
[Engine.Entities.ComponentStatePolicyAttribute(Engine.Entities.ComponentStatePolicy.PrototypeData | Engine.Entities.ComponentStatePolicy.RuntimeState | Engine.Entities.ComponentStatePolicy.Replicated | Engine.Entities.ComponentStatePolicy.Persisted)]
public sealed class StationStorageComponent : IComponent
{
    public const int DefaultCapacity = 100_000;
    public const int MaximumCapacity = 1_000_000_000;
    public const int MaximumResourceKinds = 64;

    private readonly SortedDictionary<string, int> _resources = new(StringComparer.Ordinal);

    public StationStorageComponent(int capacity = DefaultCapacity)
    {
        if (capacity <= 0 || capacity > MaximumCapacity)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        Capacity = capacity;
    }

    public StationStorageComponent(
        int capacity,
        IEnumerable<KeyValuePair<string, int>> resources)
        : this(capacity)
    {
        ArgumentNullException.ThrowIfNull(resources);
        foreach (KeyValuePair<string, int> resource in resources)
        {
            if (AddResource(resource.Key, resource.Value) != resource.Value)
                throw new ArgumentException(
                    "Содержимое хранилища превышает вместимость или содержит некорректные ресурсы.",
                    nameof(resources));
        }
    }

    public int Capacity { get; }
    public int UsedCapacity => _resources.Values.Sum();
    public int FreeCapacity => Capacity - UsedCapacity;
    public IReadOnlyDictionary<string, int> Resources => _resources;

    /// <summary>Принимает столько ресурса, сколько помещается, и возвращает принятое количество.</summary>
    public int AddResource(string resourceId, int requestedUnits)
    {
        if (!AsteroidComponent.IsValidResourceId(resourceId))
            throw new ArgumentException("Идентификатор ресурса некорректен.", nameof(resourceId));
        if (requestedUnits <= 0)
            throw new ArgumentOutOfRangeException(nameof(requestedUnits));

        if (!_resources.ContainsKey(resourceId) && _resources.Count >= MaximumResourceKinds)
            return 0;

        int accepted = Math.Min(requestedUnits, FreeCapacity);
        if (accepted <= 0)
            return 0;

        _resources.TryGetValue(resourceId, out int current);
        _resources[resourceId] = checked(current + accepted);
        return accepted;
    }


    /// <summary>Списывает до запрошенного количества ресурса и возвращает фактически списанное количество.</summary>
    public int RemoveResource(string resourceId, int requestedUnits)
    {
        if (!AsteroidComponent.IsValidResourceId(resourceId))
            throw new ArgumentException("Идентификатор ресурса некорректен.", nameof(resourceId));
        if (requestedUnits <= 0)
            throw new ArgumentOutOfRangeException(nameof(requestedUnits));

        if (!_resources.TryGetValue(resourceId, out int available))
            return 0;

        int removed = Math.Min(available, requestedUnits);
        if (removed == available)
            _resources.Remove(resourceId);
        else
            _resources[resourceId] = available - removed;

        return removed;
    }
}
