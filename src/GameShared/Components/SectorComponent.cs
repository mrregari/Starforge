using Engine.Entities;
using GameShared.World;

namespace GameShared.Components;

/// <summary>Текущая пространственная принадлежность игровой сущности.</summary>
public sealed class SectorComponent(SectorCoordinates coordinates = default) : IComponent
{
    public SectorCoordinates Coordinates { get; internal set; } = coordinates;
}
