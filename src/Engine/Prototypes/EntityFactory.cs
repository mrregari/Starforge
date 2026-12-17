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

        var prototype = prototypes.Get(prototypeId);
        if (prototype.IsAbstract)
            throw new InvalidOperationException($"Абстрактный прототип «{prototypeId}» нельзя создать напрямую.");

        var entity = new Entity(Interlocked.Increment(ref _nextEntityId), prototype.Id,
            prototype.Name ?? prototype.Id);

        foreach (var componentDefinition in prototype.Components)
            entity.AddComponent(components.Create(componentDefinition));

        return entity;
    }
}
