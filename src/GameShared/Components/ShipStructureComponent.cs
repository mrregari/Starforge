using Engine.Entities;
using Engine.Structures;

namespace GameShared.Components;

/// <summary>Авторитетная блочная конструкция корабля, принадлежащая ECS-сущности.</summary>
public sealed class ShipStructureComponent(BlockStructure structure) : IComponent
{
    public BlockStructure Structure { get; } =
        structure ?? throw new ArgumentNullException(nameof(structure));
}
