using System.Numerics;
using Engine.Entities;
using GameShared.Components;

namespace GameShared.Systems;

/// <summary>
/// Применяет тягу и управляющий момент к скоростям корабля.
/// После отпускания клавиш корабль сохраняет инерцию и постепенно замедляется.
/// </summary>
public sealed class ShipControlSystem : IEntitySystem
{
    public const float MaximumForwardSpeed = 12f;
    public const float MaximumAngularSpeed = 1.2f;
    public const float MaximumThrust = 800f;
    public const float MaximumTorque = 200f;
    public const float LinearDamping = 0.06f;
    public const float AngularDamping = 1f;

    public void Update(EntityManager entities, float deltaSeconds)
    {
        ArgumentNullException.ThrowIfNull(entities);
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));

        if (deltaSeconds == 0f)
            return;

        foreach (Entity entity in entities.Query<TransformComponent, PhysicsComponent>())
        {
            if (!entity.TryGetComponent<ShipControlComponent>(out ShipControlComponent? control)
                || control is null)
                continue;

            TransformComponent transform = entity.GetComponent<TransformComponent>();
            PhysicsComponent physics = entity.GetComponent<PhysicsComponent>();
            float maximumThrust = MaximumThrust;
            float maximumTorque = MaximumTorque;
            if (entity.TryGetComponent<ShipStructureComponent>(out ShipStructureComponent? shipStructure)
                && shipStructure is not null)
            {
                ShipPropulsionStats propulsion = shipStructure.GetPropulsionStats();
                maximumThrust = propulsion.AvailableThrust;
                maximumTorque = propulsion.AvailableManeuveringTorque;

                float structureMass = shipStructure.Structure.Stats.TotalMass;
                if (float.IsFinite(structureMass) && structureMass > 0f)
                    physics.SetMass(structureMass);
            }

            ShipControlState input = control.Input;

            // W/S задают продольную тягу вдоль локальной оси Z,
            // A/D — боковую тягу вдоль локальной оси X.
            // Нормализация не позволяет диагональному движению получить больше мощности.
            Vector2 translationInput = new(input.Strafe, input.Throttle);
            float inputLengthSquared = translationInput.LengthSquared();
            if (inputLengthSquared > 1f)
                translationInput /= MathF.Sqrt(inputLengthSquared);

            float accelerationMagnitude = maximumThrust / physics.Mass;
            Vector3 localAcceleration = new(
                translationInput.X * accelerationMagnitude,
                0f,
                -translationInput.Y * accelerationMagnitude);
            Vector3 acceleration = Vector3.Transform(localAcceleration, transform.Rotation);
            Vector3 velocity = physics.LinearVelocity + acceleration * deltaSeconds;

            float speedSquared = velocity.LengthSquared();
            float maximumSpeedSquared = MaximumForwardSpeed * MaximumForwardSpeed;
            if (speedSquared > maximumSpeedSquared)
                velocity *= MaximumForwardSpeed / MathF.Sqrt(speedSquared);

            velocity *= MathF.Exp(-LinearDamping * deltaSeconds);
            physics.LinearVelocity = velocity;

            // Ввод вращения задаёт угловое ускорение, а не мгновенную угловую скорость.
            Vector3 localAngularAcceleration = new(
                input.Pitch * maximumTorque / physics.Mass,
                input.Yaw * maximumTorque / physics.Mass,
                input.Roll * maximumTorque / physics.Mass);
            Vector3 angularAcceleration = Vector3.Transform(localAngularAcceleration, transform.Rotation);
            Vector3 angularVelocity = physics.AngularVelocity + angularAcceleration * deltaSeconds;

            float angularSpeedSquared = angularVelocity.LengthSquared();
            float maximumAngularSpeedSquared = MaximumAngularSpeed * MaximumAngularSpeed;
            if (angularSpeedSquared > maximumAngularSpeedSquared)
                angularVelocity *= MaximumAngularSpeed / MathF.Sqrt(angularSpeedSquared);

            angularVelocity *= MathF.Exp(-AngularDamping * deltaSeconds);
            physics.AngularVelocity = angularVelocity;
        }
    }
}
