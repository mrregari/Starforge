using Engine.Entities;

namespace GameShared.Components;

/// <summary>
/// Постоянная идентичность игрового корабля и подтверждённого владельца.
/// В отличие от ECS EntityId, ShipId не меняется при переносе между секторами.
/// </summary>
[Engine.Entities.ComponentStatePolicyAttribute(Engine.Entities.ComponentStatePolicy.RuntimeState | Engine.Entities.ComponentStatePolicy.Persisted)]
public sealed class ShipOwnershipComponent : IComponent
{
    public ShipOwnershipComponent(Guid shipId, Guid ownerPlayerId)
    {
        if (shipId == Guid.Empty)
            throw new ArgumentException("ShipId не может быть пустым.", nameof(shipId));
        if (ownerPlayerId == Guid.Empty)
            throw new ArgumentException("OwnerPlayerId не может быть пустым.", nameof(ownerPlayerId));

        ShipId = shipId;
        OwnerPlayerId = ownerPlayerId;
    }

    public Guid ShipId { get; }
    public Guid OwnerPlayerId { get; }
}
