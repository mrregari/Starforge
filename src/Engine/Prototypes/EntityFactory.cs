using System.Threading;
using Engine.Entities;

namespace Engine.Prototypes;

/// <summary>Создаёт сущности из разрешённых прототипов.</summary>
public sealed class EntityFactory(PrototypeManager prototypes, ComponentFactoryRegistry components)
{
    private static long _nextEntityId;

    public Entity Create(string prototypeId)
    {
        ArgumentNullException.ThrowIfNull(prototypes);
        ArgumentNullException.ThrowIfNull(components);

        PrototypeDefinition prototype = prototypes.Get(prototypeId);
        if (prototype.IsAbstract)
            throw new InvalidOperationException($"Абстрактный прототип «{prototypeId}» нельзя создать напрямую.");

        long id = Interlocked.Increment(ref _nextEntityId);
        return CreateEntity(prototype, id, prototype.Name ?? prototype.Id);
    }

    /// <summary>
    /// Восстанавливает сущность с ранее сохранённым идентификатором.
    /// Счётчик новых ID продвигается вперёд, чтобы после загрузки не создавать коллизии.
    /// </summary>
    public Entity CreateRestored(long entityId, string prototypeId, string name)
    {
        if (entityId <= 0)
            throw new ArgumentOutOfRangeException(nameof(entityId));
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        PrototypeDefinition prototype = prototypes.Get(prototypeId);
        if (prototype.IsAbstract)
            throw new InvalidOperationException($"Абстрактный прототип «{prototypeId}» нельзя восстановить напрямую.");

        ObserveEntityId(entityId);
        return CreateEntity(prototype, entityId, name);
    }

    private Entity CreateEntity(PrototypeDefinition prototype, long id, string name)
    {
        var entity = new Entity(id, prototype.Id, name);
        foreach (PrototypeComponentDefinition componentDefinition in prototype.Components)
            entity.AddComponent(components.Create(componentDefinition));
        return entity;
    }

    private static void ObserveEntityId(long entityId)
    {
        long current = Interlocked.Read(ref _nextEntityId);
        while (current < entityId)
        {
            long observed = Interlocked.CompareExchange(ref _nextEntityId, entityId, current);
            if (observed == current)
                return;
            current = observed;
        }
    }
}
