using Engine.Entities;
using GameShared.World;

namespace GameShared.Components;

/// <summary>Текущая постоянная принадлежность игровой сущности к сектору галактики.</summary>
[Engine.Entities.ComponentStatePolicyAttribute(Engine.Entities.ComponentStatePolicy.RuntimeState)]
public sealed class SectorComponent(SectorId id) : IComponent
{
    public SectorId Id { get; internal set; } = id;
}
