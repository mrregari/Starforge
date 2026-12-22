using System.Numerics;
using Engine.Entities;
using Engine.Structures;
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
    private const float AutomaticBrakeStopSpeed = 0.05f;
    private const float ActuatorAngularAccelerationInfluence = 0.15f;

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
            float maximumTorque = MaximumTorque;
            ShipStructureComponent? shipStructure = null;
            ShipManeuveringStats maneuveringStats = ShipManeuveringStats.None;
            if (entity.TryGetComponent<ShipStructureComponent>(out ShipStructureComponent? attachedStructure)
                && attachedStructure is not null)
            {
                if (attachedStructure.Structure.IsDestroyed)
                {
                    control.SetInput(ShipControlState.Neutral);
                    physics.LinearVelocity = Vector3.Zero;
                    physics.AngularVelocity = Vector3.Zero;
                    continue;
                }

                shipStructure = attachedStructure;
                ShipPropulsionStats propulsion = shipStructure.GetPropulsionStats();
                maneuveringStats = shipStructure.GetManeuveringStats();

                float structureMass = shipStructure.Structure.Stats.TotalMass;
                if (float.IsFinite(structureMass) && structureMass > 0f)
                    physics.SetMass(structureMass);
            }

            ShipControlState input = control.Input;

            // Для корабля с блочной конструкцией все роли shipActuator проходят через
            // единый серверный allocator. Скорость переводится в локальные оси для торможения.
            Vector3 requestedLocalThrust = new(input.Strafe, input.Vertical, -input.Throttle);
            float inputLengthSquared = requestedLocalThrust.LengthSquared();
            if (inputLengthSquared > 1f)
                requestedLocalThrust /= MathF.Sqrt(inputLengthSquared);

            ShipThrustWrench thrustWrench;
            if (shipStructure is not null)
            {
                Vector3 localVelocity = Vector3.Transform(
                    physics.LinearVelocity,
                    Quaternion.Inverse(transform.Rotation));
                thrustWrench = shipStructure.SimulateActuators(
                    input,
                    localVelocity,
                    deltaSeconds,
                    physics.Mass);
            }
            else
            {
                thrustWrench = new ShipThrustWrench(
                    requestedLocalThrust * MaximumThrust,
                    Vector3.Zero);
            }

            Vector3 localAcceleration = thrustWrench.Force / physics.Mass;
            Vector3 acceleration = Vector3.Transform(localAcceleration, transform.Rotation);
            Vector3 velocity = physics.LinearVelocity + acceleration * deltaSeconds;

            float speedSquared = velocity.LengthSquared();
            float maximumSpeedSquared = MaximumForwardSpeed * MaximumForwardSpeed;
            if (speedSquared > maximumSpeedSquared)
                velocity *= MaximumForwardSpeed / MathF.Sqrt(speedSquared);

            velocity *= MathF.Exp(-LinearDamping * deltaSeconds);
            if (requestedLocalThrust.LengthSquared() <= 1e-12f
                && velocity.LengthSquared() <= AutomaticBrakeStopSpeed * AutomaticBrakeStopSpeed)
            {
                velocity = Vector3.Zero;
            }
            physics.LinearVelocity = velocity;

            // У корабля с блочной конструкцией поворот обеспечивает встроенный контур
            // ориентации. Его сила зависит от радиуса инерции корпуса, а не от наличия
            // маневровых сопел. Реальные приводы могут добавить не более 15% этого ускорения.
            Vector3 localAngularAcceleration;
            if (shipStructure is not null)
            {
                localAngularAcceleration = new Vector3(
                    input.Pitch * maneuveringStats.ControlAngularAcceleration.X,
                    input.Yaw * maneuveringStats.ControlAngularAcceleration.Y,
                    input.Roll * maneuveringStats.ControlAngularAcceleration.Z);

                StructureInertiaTensor inertia = shipStructure.Structure.Stats.InertiaTensor;
                Vector3 localAngularVelocity = Vector3.Transform(
                    physics.AngularVelocity,
                    Quaternion.Inverse(transform.Rotation));

                // Размерный автопилот не отменяет физику свободного вращения:
                // учитываем гироскопическую прецессию даже без внешнего момента.
                if (inertia.TryMultiply(localAngularVelocity, out Vector3 angularMomentum))
                {
                    Vector3 gyroscopicTorque = Vector3.Cross(localAngularVelocity, angularMomentum);
                    if (inertia.TrySolve(-gyroscopicTorque, out Vector3 gyroscopicAcceleration))
                        localAngularAcceleration += gyroscopicAcceleration;
                }

                // Силы и моменты реальных двигателей сохраняются, но их влияние ограничено.
                // Это не позволяет неудачному плечу сопла полностью лишить корабль управляемости
                // или раскрутить его сильнее размерного контура.
                if (inertia.TrySolve(thrustWrench.Torque, out Vector3 actuatorAngularAcceleration))
                {
                    Vector3 actuatorLimit = maneuveringStats.ControlAngularAcceleration
                        * ActuatorAngularAccelerationInfluence;
                    actuatorAngularAcceleration = Vector3.Clamp(
                        actuatorAngularAcceleration,
                        -actuatorLimit,
                        actuatorLimit);
                    localAngularAcceleration += actuatorAngularAcceleration;
                }
            }
            else
            {
                // Старый scalar fallback для ECS-сущностей без физической блочной структуры.
                Vector3 localTorque = thrustWrench.Torque + new Vector3(
                    input.Pitch * maximumTorque,
                    input.Yaw * maximumTorque,
                    input.Roll * maximumTorque);
                localAngularAcceleration = localTorque / physics.Mass;
            }

            // PhysicsComponent хранит угловую скорость в мировых координатах.
            Vector3 angularAcceleration = Vector3.Transform(localAngularAcceleration, transform.Rotation);
            Vector3 angularVelocity = physics.AngularVelocity + angularAcceleration * deltaSeconds;

            if (shipStructure is not null)
            {
                // Ограничители заданы в осях корпуса, а PhysicsComponent хранит скорость в мировых осях.
                Vector3 localAngularVelocityNext = Vector3.Transform(
                    angularVelocity,
                    Quaternion.Inverse(transform.Rotation));
                localAngularVelocityNext = maneuveringStats.Clamp(localAngularVelocityNext);
                angularVelocity = Vector3.Transform(localAngularVelocityNext, transform.Rotation);
            }
            else
            {
                // Для ECS-сущностей без блочной конструкции сохраняем прежний общий cap.
                float angularSpeedSquared = angularVelocity.LengthSquared();
                float maximumAngularSpeedSquared = MaximumAngularSpeed * MaximumAngularSpeed;
                if (angularSpeedSquared > maximumAngularSpeedSquared)
                    angularVelocity *= MaximumAngularSpeed / MathF.Sqrt(angularSpeedSquared);
            }

            angularVelocity *= MathF.Exp(-AngularDamping * deltaSeconds);
            physics.AngularVelocity = angularVelocity;
        }
    }
}
