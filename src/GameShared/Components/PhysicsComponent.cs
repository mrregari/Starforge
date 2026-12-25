using System.Numerics;
using Engine.Entities;

namespace GameShared.Components;

/// <summary>Кинематическое движение сущности: линейная и угловая скорость в мировых координатах.</summary>
[Engine.Entities.ComponentStatePolicyAttribute(Engine.Entities.ComponentStatePolicy.PrototypeData | Engine.Entities.ComponentStatePolicy.RuntimeState | Engine.Entities.ComponentStatePolicy.Persisted)]
public sealed class PhysicsComponent : IComponent
{
    private Vector3 _linearVelocity;
    private Vector3 _angularVelocity;

    public PhysicsComponent(float mass, Vector3 linearVelocity, Vector3 angularVelocity)
    {
        if (!float.IsFinite(mass) || mass <= 0f)
            throw new ArgumentOutOfRangeException(nameof(mass), "Масса должна быть положительным конечным числом.");

        Mass = mass;
        LinearVelocity = linearVelocity;
        AngularVelocity = angularVelocity;
    }

    public float Mass { get; private set; }

    /// <summary>Обновляет массу после изменения состава модулей корабля.</summary>
    public void SetMass(float mass)
    {
        if (!float.IsFinite(mass) || mass <= 0f)
            throw new ArgumentOutOfRangeException(nameof(mass), "Масса должна быть положительным конечным числом.");

        Mass = mass;
    }

    public Vector3 LinearVelocity
    {
        get => _linearVelocity;
        set
        {
            ValidateVelocity(value, nameof(LinearVelocity));
            _linearVelocity = value;
        }
    }

    public Vector3 AngularVelocity
    {
        get => _angularVelocity;
        set
        {
            ValidateVelocity(value, nameof(AngularVelocity));
            _angularVelocity = value;
        }
    }

    private static void ValidateVelocity(Vector3 value, string parameterName)
    {
        if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z)
            || !float.IsFinite(value.LengthSquared()))
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                "Скорость должна содержать конечные значения с конечной длиной вектора.");
        }
    }
}
