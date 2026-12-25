using Engine.Entities;

namespace GameShared.Components;

/// <summary>
/// Постоянная идентичность мировой сущности. Не заменяет локальный ECS Entity.Id:
/// значение сохраняется между рестартами и остаётся неизменным при переносе между секторами.
/// </summary>
[Engine.Entities.ComponentStatePolicyAttribute(Engine.Entities.ComponentStatePolicy.RuntimeState | Engine.Entities.ComponentStatePolicy.Persisted)]
public sealed class PersistentEntityIdComponent : IComponent
{
    public PersistentEntityIdComponent(Guid value)
    {
        if (value == Guid.Empty)
            throw new ArgumentException("Persistent entity ID не может быть пустым.", nameof(value));

        Value = value;
    }

    public Guid Value { get; }
}
