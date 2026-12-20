using System.Numerics;
using Engine.Entities;
using GameShared.Components;
using GameShared.Physics;

namespace GameShared.Systems;

/// <summary>Применяет линейную и угловую скорость к трансформам сущностей.</summary>
public sealed class KinematicMovementSystem(PhysicsStepContext? stepContext = null) : IEntitySystem
{
    private const float MinAngularSpeedSquared = 1e-12f;
    private readonly PhysicsStepContext? _stepContext = stepContext;

    public void Update(EntityManager entities, float deltaSeconds)
    {
        ArgumentNullException.ThrowIfNull(entities);
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));

        _stepContext?.BeginStep();
        foreach (Entity entity in entities.Query<TransformComponent, PhysicsComponent>())
        {
            TransformComponent transform = entity.GetComponent<TransformComponent>();
            PhysicsComponent physics = entity.GetComponent<PhysicsComponent>();
            _stepContext?.CaptureStartPose(entity.Id, transform.Position, transform.Rotation);

            transform.Position += physics.LinearVelocity * deltaSeconds;

            Vector3 angularVelocity = physics.AngularVelocity;
            float angularSpeedSquared = angularVelocity.LengthSquared();
            if (angularSpeedSquared <= MinAngularSpeedSquared)
                continue;

            float angularSpeed = MathF.Sqrt(angularSpeedSquared);
            Quaternion deltaRotation = Quaternion.CreateFromAxisAngle(
                angularVelocity / angularSpeed,
                angularSpeed * deltaSeconds);
            transform.Rotation = Quaternion.Normalize(
                Quaternion.Concatenate(transform.Rotation, deltaRotation));
        }
    }
}
