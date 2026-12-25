using System.Numerics;
using Engine.Scene;

namespace Engine.Entities;

/// <summary>Компонент положения, поворота и масштаба. Использует существующий Transform движка.</summary>
[Engine.Entities.ComponentStatePolicyAttribute(Engine.Entities.ComponentStatePolicy.PrototypeData | Engine.Entities.ComponentStatePolicy.RuntimeState | Engine.Entities.ComponentStatePolicy.Replicated | Engine.Entities.ComponentStatePolicy.Persisted)]
public sealed class TransformComponent : IComponent
{
    public Transform Transform { get; } = new();

    public Vector3 Position
    {
        get => Transform.Position;
        set => Transform.Position = value;
    }

    public Quaternion Rotation
    {
        get => Transform.Rotation;
        set => Transform.Rotation = value;
    }

    public Vector3 Scale
    {
        get => Transform.Scale;
        set => Transform.Scale = value;
    }
}
