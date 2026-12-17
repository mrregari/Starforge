using System.Numerics;
using Engine.Entities;

namespace GameShared.Components;

/// <summary>Кинематическое движение сущности: линейная и угловая скорость в мировых координатах.</summary>
public sealed class PhysicsComponent : IComponent
{
    public PhysicsComponent(float mass, Vector3 linearVelocity, Vector3 angularVelocity)
    {
        if (!float.IsFinite(mass) || mass <= 0f)
            throw new ArgumentOutOfRangeException(nameof(mass), "Масса должна быть положительным конечным числом.");
        if (!IsFinite(linearVelocity))
            throw new ArgumentOutOfRangeException(nameof(linearVelocity), "Линейная скорость должна содержать конечные числа.");
        if (!IsFinite(angularVelocity))
            throw new ArgumentOutOfRangeException(nameof(angularVelocity), "Угловая скорость должна содержать конечные числа.");

        Mass = mass;
        LinearVelocity = linearVelocity;
        AngularVelocity = angularVelocity;
    }

    public float Mass { get; }
    public Vector3 LinearVelocity { get; set; }
    public Vector3 AngularVelocity { get; set; }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
