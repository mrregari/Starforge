using System.Numerics;
using Engine.Entities;
using GameShared.Components;

namespace GameShared.Systems;

/// <summary>Состояние исполнительного модуля между шагами авторитетной симуляции.</summary>
internal sealed class ShipActuatorRuntimeState
{
    public float OutputLevel { get; set; }
    public Vector3 CurrentDirection { get; set; }
    public bool HasDirection { get; set; }
    public float StoredAngularMomentum { get; set; }
}

/// <summary>Результат распределения команды по установленным исполнительным модулям.</summary>
internal readonly record struct ShipActuatorAllocationResult(
    ShipThrustWrench Wrench,
    float PowerConsumed,
    float HeatGenerated,
    int ActiveActuatorCount);

/// <summary>
/// Детерминированный начальный allocator 6DOF: учитывает силы сопел,
/// моменты через плечо, векторизацию, реактивное торможение и насыщение маховиков.
/// </summary>
internal static class ShipActuatorAllocator
{
    private const float Epsilon = 1e-6f;
    private const float AutomaticBrakeDeadZone = 0.03f;

    public static ShipActuatorAllocationResult Allocate(
        ShipActuatorInstance[] orderedActuators,
        Vector3 centerOfMass,
        ShipControlState input,
        Vector3 localLinearVelocity,
        float deltaSeconds,
        float mass,
        float availablePower,
        float legacyManeuveringTorque,
        Dictionary<long, ShipActuatorRuntimeState> runtimeStates,
        ActuatorCommand[] commandBuffer)
    {
        ArgumentNullException.ThrowIfNull(orderedActuators);
        ArgumentNullException.ThrowIfNull(runtimeStates);
        ArgumentNullException.ThrowIfNull(commandBuffer);
        if (commandBuffer.Length < orderedActuators.Length)
            throw new ArgumentException("Буфер команд меньше числа установленных приводов.", nameof(commandBuffer));
        if (!input.IsValid)
            throw new ArgumentOutOfRangeException(nameof(input));
        if (!IsFinite(centerOfMass) || !IsFinite(localLinearVelocity))
            throw new ArgumentOutOfRangeException(nameof(localLinearVelocity));
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));
        if (!float.IsFinite(mass) || mass <= 0f)
            throw new ArgumentOutOfRangeException(nameof(mass));
        if (!float.IsFinite(availablePower) || availablePower < 0f)
            throw new ArgumentOutOfRangeException(nameof(availablePower));
        if (!float.IsFinite(legacyManeuveringTorque) || legacyManeuveringTorque < 0f)
            throw new ArgumentOutOfRangeException(nameof(legacyManeuveringTorque));

        if (deltaSeconds <= 0f)
            return new ShipActuatorAllocationResult(ShipThrustWrench.Zero, 0f, 0f, 0);

        // orderedActuators is sorted and cached by ShipStructureComponent per GeometryRevision.
        // Stale runtime states are pruned when that cache is rebuilt.

        Vector3 requestedLinearThrust = new(input.Strafe, input.Vertical, -input.Throttle);
        float requestedLengthSquared = requestedLinearThrust.LengthSquared();
        bool hasManualTranslation = requestedLengthSquared > Epsilon * Epsilon;
        float requestedMagnitude = 0f;
        Vector3 requestedDirection = Vector3.Zero;
        if (hasManualTranslation)
        {
            requestedMagnitude = MathF.Min(MathF.Sqrt(requestedLengthSquared), 1f);
            requestedDirection = Vector3.Normalize(requestedLinearThrust);
        }

        float speed = localLinearVelocity.Length();
        Vector3 brakingDirection = speed > Epsilon
            ? -localLinearVelocity / speed
            : Vector3.Zero;
        float maximumBrakingForce = speed > Epsilon
            ? speed * mass / deltaSeconds
            : 0f;
        bool automaticBraking = !hasManualTranslation && speed > AutomaticBrakeDeadZone;
        if (automaticBraking)
        {
            // Когда линейный ввод отпущен, используем установленные сопла для
            // тяги строго против текущей скорости, а не бесплатное затухание импульса.
            requestedMagnitude = 1f;
            requestedDirection = brakingDirection;
        }

        // Команды принадлежат ShipStructureComponent и повторно используются между тиками.
        ActuatorCommand[] commands = commandBuffer;
        int commandCount = 0;
        foreach (ShipActuatorInstance actuator in orderedActuators)
        {
            if (actuator.InstanceId <= 0
                || !float.IsFinite(actuator.MaximumThrust)
                || !float.IsFinite(actuator.MaximumTorque)
                || !float.IsFinite(actuator.PowerDraw)
                || !float.IsFinite(actuator.HeatOutput)
                || !float.IsFinite(actuator.ResponseTimeSeconds)
                || actuator.MaximumThrust < 0f
                || actuator.MaximumTorque < 0f
                || actuator.PowerDraw < 0f
                || actuator.HeatOutput < 0f)
                continue;

            if (!runtimeStates.TryGetValue(actuator.InstanceId, out ShipActuatorRuntimeState? state))
            {
                state = new ShipActuatorRuntimeState
                {
                    CurrentDirection = actuator.ThrustDirection,
                    HasDirection = true
                };
                runtimeStates.Add(actuator.InstanceId, state);
            }

            ActuatorCommand command;
            if (commands[commandCount] is { } reusableCommand)
            {
                command = reusableCommand;
                command.Reset(actuator, state);
            }
            else
            {
                command = new ActuatorCommand(actuator, state);
                commands[commandCount] = command;
            }

            switch (actuator.Role)
            {
                case ShipActuatorRole.MainEngine:
                case ShipActuatorRole.ManeuveringThruster:
                    if (requestedMagnitude > 0f && actuator.MaximumThrust > 0f)
                    {
                        float alignment = MathF.Max(
                            0f,
                            Vector3.Dot(actuator.ThrustDirection, requestedDirection));
                        command.DesiredThrottle = alignment * requestedMagnitude;
                        command.IsAutomaticBrakeCommand = automaticBraking && command.DesiredThrottle > 0f;
                    }
                    break;

                case ShipActuatorRole.VectoringEngine:
                    if (requestedMagnitude > 0f && actuator.MaximumThrust > 0f)
                    {
                        command.DesiredDirection = ClampDirectionToCone(
                            actuator.ThrustDirection,
                            requestedDirection,
                            actuator.MaximumGimbalAngleDegrees);
                        float alignment = MathF.Max(
                            0f,
                            Vector3.Dot(command.DesiredDirection, requestedDirection));
                        command.DesiredThrottle = alignment * requestedMagnitude;
                        command.IsAutomaticBrakeCommand = automaticBraking && command.DesiredThrottle > 0f;
                    }
                    break;

                case ShipActuatorRole.BrakeThruster:
                {
                    float brakeCommand = automaticBraking ? 1f : input.Brake;
                    if (brakeCommand > 0f && speed > Epsilon && actuator.MaximumThrust > 0f)
                    {
                        float alignment = MathF.Max(
                            0f,
                            Vector3.Dot(actuator.ThrustDirection, brakingDirection));
                        command.DesiredThrottle = alignment * brakeCommand;
                        command.IsAutomaticBrakeCommand = automaticBraking && command.DesiredThrottle > 0f;
                    }
                    break;
                }
            }

            commandCount++;
        }

        // Ограничиваем тормозной импульс так, чтобы команда не могла развернуть скорость.
        if (automaticBraking)
        {
            float requestedBrakeForce = 0f;
            for (int index = 0; index < commandCount; index++)
            {
                ActuatorCommand command = commands[index];
                if (!command.IsAutomaticBrakeCommand)
                    continue;

                Vector3 direction = command.Actuator.Role == ShipActuatorRole.VectoringEngine
                    ? command.DesiredDirection
                    : command.Actuator.ThrustDirection;
                requestedBrakeForce += command.Actuator.MaximumThrust
                    * command.DesiredThrottle
                    * MathF.Max(0f, Vector3.Dot(direction, brakingDirection));
            }
            float brakeScale = requestedBrakeForce > maximumBrakingForce && requestedBrakeForce > Epsilon
                ? maximumBrakingForce / requestedBrakeForce
                : 1f;
            for (int commandIndex = 0; commandIndex < commandCount; commandIndex++)
            {
                ActuatorCommand command = commands[commandIndex];
                if (command.IsAutomaticBrakeCommand)
                    command.DesiredThrottle *= brakeScale;
            }
        }
        else if (input.Brake > 0f)
        {
            // Ручной тормоз при одновременной тяге ограничивает только BrakeThruster.
            float requestedBrakeForce = 0f;
            for (int index = 0; index < commandCount; index++)
            {
                ActuatorCommand command = commands[index];
                if (command.Actuator.Role == ShipActuatorRole.BrakeThruster)
                    requestedBrakeForce += command.Actuator.MaximumThrust * command.DesiredThrottle;
            }
            float brakeScale = requestedBrakeForce > maximumBrakingForce && requestedBrakeForce > Epsilon
                ? maximumBrakingForce / requestedBrakeForce
                : 1f;
            for (int commandIndex = 0; commandIndex < commandCount; commandIndex++)
            {
                ActuatorCommand command = commands[commandIndex];
                if (command.Actuator.Role == ShipActuatorRole.BrakeThruster)
                    command.DesiredThrottle *= brakeScale;
            }
        }

        // Ёмкость по моменту считается отдельно для положительного и отрицательного
        // направления каждой оси: одностороннее сопло не должно давать фиктивный реверс.
        Vector3 positiveTorqueCapacity = Vector3.Zero;
        Vector3 negativeTorqueCapacity = Vector3.Zero;
        for (int commandIndex = 0; commandIndex < commandCount; commandIndex++)
        {
            ActuatorCommand command = commands[commandIndex];
            ShipActuatorInstance actuator = command.Actuator;
            if (actuator.Role is ShipActuatorRole.AttitudeThruster or ShipActuatorRole.ManeuveringThruster)
            {
                float remainingThrust = actuator.MaximumThrust * (1f - command.DesiredThrottle);
                Vector3 momentPerNewton = Vector3.Cross(
                    actuator.Position - centerOfMass,
                    actuator.ThrustDirection);
                AddDirectionalCapacity(
                    momentPerNewton * remainingThrust,
                    ref positiveTorqueCapacity,
                    ref negativeTorqueCapacity);
            }
            else if (actuator.Role == ShipActuatorRole.ReactionWheel)
            {
                Vector3 capacity = Vector3.Abs(actuator.TorqueAxis) * actuator.MaximumTorque;
                positiveTorqueCapacity += capacity;
                negativeTorqueCapacity += capacity;
            }
        }

        Vector3 requestedTorque = new(
            input.Pitch * CapacityForDirection(input.Pitch, positiveTorqueCapacity.X, negativeTorqueCapacity.X, legacyManeuveringTorque),
            input.Yaw * CapacityForDirection(input.Yaw, positiveTorqueCapacity.Y, negativeTorqueCapacity.Y, legacyManeuveringTorque),
            input.Roll * CapacityForDirection(input.Roll, positiveTorqueCapacity.Z, negativeTorqueCapacity.Z, legacyManeuveringTorque));

        // Сначала распределяем момент между соплами. Их линейная сила остаётся
        // в итоговом wrench, а не исчезает в искусственном torque-only преобразовании.
        Vector3 remainingTorque = requestedTorque;
        for (int pass = 0; pass < 3; pass++)
        {
            for (int commandIndex = 0; commandIndex < commandCount; commandIndex++)
            {
                ActuatorCommand command = commands[commandIndex];
                ShipActuatorInstance actuator = command.Actuator;
                if (actuator.Role is not (ShipActuatorRole.AttitudeThruster or ShipActuatorRole.ManeuveringThruster)
                    || actuator.MaximumThrust <= 0f)
                    continue;

                Vector3 momentPerNewton = Vector3.Cross(
                    actuator.Position - centerOfMass,
                    actuator.ThrustDirection);
                float momentLengthSquared = momentPerNewton.LengthSquared();
                float remainingThrust = actuator.MaximumThrust * (1f - command.DesiredThrottle);
                if (!float.IsFinite(momentLengthSquared)
                    || momentLengthSquared <= Epsilon * Epsilon
                    || remainingThrust <= Epsilon)
                    continue;

                float requestedForce = Vector3.Dot(remainingTorque, momentPerNewton) / momentLengthSquared;
                float allocatedForce = Math.Clamp(requestedForce, 0f, remainingThrust);
                if (allocatedForce <= Epsilon)
                    continue;

                command.DesiredThrottle = Math.Clamp(
                    command.DesiredThrottle + allocatedForce / actuator.MaximumThrust,
                    0f,
                    1f);
                remainingTorque -= momentPerNewton * allocatedForce;
            }
        }

        // Маховики используют оставшийся момент и могут работать в обе стороны.
        // Их накопленный импульс изменяется с противоположным знаком относительно корпуса.
        for (int commandIndex = 0; commandIndex < commandCount; commandIndex++)
        {
            ActuatorCommand command = commands[commandIndex];
            ShipActuatorInstance actuator = command.Actuator;
            if (actuator.Role != ShipActuatorRole.ReactionWheel || actuator.MaximumTorque <= 0f)
                continue;

            float projectedTorque = Vector3.Dot(remainingTorque, actuator.TorqueAxis);
            float allocatedTorque = Math.Clamp(
                projectedTorque,
                -actuator.MaximumTorque,
                actuator.MaximumTorque);
            command.DesiredWheelTorque = allocatedTorque;
            remainingTorque -= actuator.TorqueAxis * allocatedTorque;
        }

        Vector3 legacyTorque = new(
            HasDirectionalCapacity(input.Pitch, positiveTorqueCapacity.X, negativeTorqueCapacity.X)
                ? 0f : input.Pitch * legacyManeuveringTorque,
            HasDirectionalCapacity(input.Yaw, positiveTorqueCapacity.Y, negativeTorqueCapacity.Y)
                ? 0f : input.Yaw * legacyManeuveringTorque,
            HasDirectionalCapacity(input.Roll, positiveTorqueCapacity.Z, negativeTorqueCapacity.Z)
                ? 0f : input.Roll * legacyManeuveringTorque);

        for (int commandIndex = 0; commandIndex < commandCount; commandIndex++)

        {

            ActuatorCommand command = commands[commandIndex];
            ShipActuatorInstance actuator = command.Actuator;
            float response = ResponseAlpha(deltaSeconds, actuator.ResponseTimeSeconds);
            float targetLevel = actuator.Role == ShipActuatorRole.ReactionWheel
                ? actuator.MaximumTorque > 0f
                    ? command.DesiredWheelTorque / actuator.MaximumTorque
                    : 0f
                : command.DesiredThrottle;

            command.State.OutputLevel = Lerp(command.State.OutputLevel, targetLevel, response);

            if (actuator.Role == ShipActuatorRole.VectoringEngine)
            {
                if (!command.State.HasDirection)
                {
                    command.State.CurrentDirection = actuator.ThrustDirection;
                    command.State.HasDirection = true;
                }

                command.State.CurrentDirection = SmoothDirection(
                    command.State.CurrentDirection,
                    command.DesiredDirection,
                    response);
            }
            else
            {
                command.State.CurrentDirection = actuator.ThrustDirection;
                command.State.HasDirection = true;
            }

            if (actuator.Role == ShipActuatorRole.ReactionWheel)
            {
                float torque = command.State.OutputLevel * actuator.MaximumTorque;
                torque = LimitWheelTorque(
                    torque,
                    command.State.StoredAngularMomentum,
                    actuator.MaximumAngularMomentum,
                    deltaSeconds);
                command.State.OutputLevel = torque / actuator.MaximumTorque;
            }
            else
            {
                command.State.OutputLevel = Math.Clamp(command.State.OutputLevel, 0f, 1f);
            }
        }

        // Стабильное распределение мощности: меньший Priority обслуживается первым.
        double remainingPower = availablePower;
        for (int commandIndex = 0; commandIndex < commandCount; commandIndex++)
        {
            ActuatorCommand command = commands[commandIndex];
            ShipActuatorInstance actuator = command.Actuator;
            float level = MathF.Abs(command.State.OutputLevel);
            double requestedPower = actuator.PowerDraw * level;
            if (requestedPower > remainingPower && requestedPower > Epsilon)
            {
                float scale = (float)Math.Clamp(remainingPower / requestedPower, 0d, 1d);
                command.State.OutputLevel *= scale;
                requestedPower = remainingPower;
            }

            remainingPower = Math.Max(0d, remainingPower - requestedPower);
        }

        // Повторно ограничиваем фактическую тягу после сглаживания отклика и бюджета энергии.
        // Это учитывает и остаточную тягу двигателей, которые только начали выключаться.
        if (speed > Epsilon && maximumBrakingForce > 0f)
        {
            if (automaticBraking)
            {
                float totalProjectedForce = 0f;
                float automaticBrakeForce = 0f;
                for (int commandIndex = 0; commandIndex < commandCount; commandIndex++)
                {
                    ActuatorCommand command = commands[commandIndex];
                    ShipActuatorInstance actuator = command.Actuator;
                    if (actuator.Role == ShipActuatorRole.ReactionWheel || command.State.OutputLevel <= 0f)
                        continue;

                    Vector3 direction = actuator.Role == ShipActuatorRole.VectoringEngine
                        ? command.State.CurrentDirection
                        : actuator.ThrustDirection;
                    float projectedForce = Vector3.Dot(
                        direction * (actuator.MaximumThrust * command.State.OutputLevel),
                        brakingDirection);
                    totalProjectedForce += projectedForce;
                    if (command.IsAutomaticBrakeCommand)
                        automaticBrakeForce += MathF.Max(0f, projectedForce);
                }

                float nonAutomaticForce = totalProjectedForce - automaticBrakeForce;
                float allowedAutomaticForce = MathF.Max(0f, maximumBrakingForce - nonAutomaticForce);
                if (automaticBrakeForce > allowedAutomaticForce && automaticBrakeForce > Epsilon)
                {
                    float scale = allowedAutomaticForce / automaticBrakeForce;
                    for (int commandIndex = 0; commandIndex < commandCount; commandIndex++)
                    {
                        ActuatorCommand command = commands[commandIndex];
                        if (command.IsAutomaticBrakeCommand)
                            command.State.OutputLevel *= scale;
                    }
                }
            }
            else if (input.Brake > 0f)
            {
                float actualBrakeForce = 0f;
                for (int commandIndex = 0; commandIndex < commandCount; commandIndex++)
                {
                    ActuatorCommand command = commands[commandIndex];
                    if (command.Actuator.Role != ShipActuatorRole.BrakeThruster)
                        continue;

                    float alignment = MathF.Max(
                        0f,
                        Vector3.Dot(command.State.CurrentDirection, brakingDirection));
                    actualBrakeForce += command.Actuator.MaximumThrust
                        * command.State.OutputLevel
                        * alignment;
                }

                if (actualBrakeForce > maximumBrakingForce && actualBrakeForce > Epsilon)
                {
                    float scale = maximumBrakingForce / actualBrakeForce;
                    for (int commandIndex = 0; commandIndex < commandCount; commandIndex++)
                    {
                        ActuatorCommand command = commands[commandIndex];
                        if (command.Actuator.Role == ShipActuatorRole.BrakeThruster)
                            command.State.OutputLevel *= scale;
                    }
                }
            }
        }

        Vector3 totalForce = Vector3.Zero;
        Vector3 totalTorque = legacyTorque;
        float powerConsumed = 0f;
        float heatGenerated = 0f;
        int activeActuatorCount = 0;

        for (int commandIndex = 0; commandIndex < commandCount; commandIndex++)

        {

            ActuatorCommand command = commands[commandIndex];
            ShipActuatorInstance actuator = command.Actuator;
            float level = command.State.OutputLevel;
            if (MathF.Abs(level) <= Epsilon)
            {
                command.State.OutputLevel = 0f;
                continue;
            }

            powerConsumed += actuator.PowerDraw * MathF.Abs(level);
            heatGenerated += actuator.HeatOutput * MathF.Abs(level) * deltaSeconds;

            if (actuator.Role == ShipActuatorRole.ReactionWheel)
            {
                float requestedWheelTorque = level * actuator.MaximumTorque;
                float nextMomentum = Math.Clamp(
                    command.State.StoredAngularMomentum - requestedWheelTorque * deltaSeconds,
                    -actuator.MaximumAngularMomentum,
                    actuator.MaximumAngularMomentum);
                float appliedTorque = (command.State.StoredAngularMomentum - nextMomentum) / deltaSeconds;
                command.State.StoredAngularMomentum = nextMomentum;
                command.State.OutputLevel = appliedTorque / actuator.MaximumTorque;
                totalTorque += actuator.TorqueAxis * appliedTorque;
                if (MathF.Abs(appliedTorque) > Epsilon)
                    activeActuatorCount++;
                continue;
            }

            Vector3 direction = actuator.Role == ShipActuatorRole.VectoringEngine
                ? command.State.CurrentDirection
                : actuator.ThrustDirection;
            Vector3 force = direction * (actuator.MaximumThrust * level);
            totalForce += force;
            totalTorque += Vector3.Cross(actuator.Position - centerOfMass, force);
            activeActuatorCount++;
        }

        if (!IsFinite(totalForce) || !IsFinite(totalTorque))
            return new ShipActuatorAllocationResult(ShipThrustWrench.Zero, 0f, 0f, 0);

        return new ShipActuatorAllocationResult(
            new ShipThrustWrench(totalForce, totalTorque),
            powerConsumed,
            heatGenerated,
            activeActuatorCount);
    }

    private static float CapacityForDirection(
        float input,
        float positiveCapacity,
        float negativeCapacity,
        float legacyCapacity)
    {
        float capacity = input >= 0f ? positiveCapacity : negativeCapacity;
        return capacity > Epsilon ? capacity : legacyCapacity;
    }

    private static bool HasDirectionalCapacity(
        float input,
        float positiveCapacity,
        float negativeCapacity) =>
        (input >= 0f ? positiveCapacity : negativeCapacity) > Epsilon;

    private static void AddDirectionalCapacity(
        Vector3 contribution,
        ref Vector3 positive,
        ref Vector3 negative)
    {
        positive += Vector3.Max(contribution, Vector3.Zero);
        negative += Vector3.Max(-contribution, Vector3.Zero);
    }

    private static float LimitWheelTorque(
        float requestedTorque,
        float storedMomentum,
        float maximumMomentum,
        float deltaSeconds)
    {
        if (deltaSeconds <= 0f || maximumMomentum <= 0f)
            return 0f;

        if (requestedTorque > 0f)
        {
            float positiveHeadroom = (storedMomentum + maximumMomentum) / deltaSeconds;
            return MathF.Min(requestedTorque, MathF.Max(0f, positiveHeadroom));
        }

        if (requestedTorque < 0f)
        {
            float negativeHeadroom = (maximumMomentum - storedMomentum) / deltaSeconds;
            return MathF.Max(requestedTorque, -MathF.Max(0f, negativeHeadroom));
        }

        return 0f;
    }

    private static float ResponseAlpha(float deltaSeconds, float responseTimeSeconds) =>
        responseTimeSeconds <= Epsilon
            ? 1f
            : 1f - MathF.Exp(-deltaSeconds / responseTimeSeconds);

    private static float Lerp(float current, float target, float amount) =>
        current + (target - current) * amount;

    private static Vector3 ClampDirectionToCone(
        Vector3 baseDirection,
        Vector3 requestedDirection,
        float maximumAngleDegrees)
    {
        float baseLengthSquared = baseDirection.LengthSquared();
        float targetLengthSquared = requestedDirection.LengthSquared();
        if (baseLengthSquared <= Epsilon * Epsilon || targetLengthSquared <= Epsilon * Epsilon)
            return baseDirection;

        Vector3 origin = Vector3.Normalize(baseDirection);
        Vector3 target = Vector3.Normalize(requestedDirection);
        float dot = Math.Clamp(Vector3.Dot(origin, target), -1f, 1f);
        float angle = MathF.Acos(dot);
        float maximumAngle = Math.Clamp(maximumAngleDegrees, 0f, 90f) * (MathF.PI / 180f);
        if (angle <= maximumAngle)
            return target;

        Vector3 rotationAxis = Vector3.Cross(origin, target);
        if (rotationAxis.LengthSquared() <= Epsilon * Epsilon)
        {
            Vector3 helper = MathF.Abs(origin.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            rotationAxis = Vector3.Cross(origin, helper);
        }

        rotationAxis = Vector3.Normalize(rotationAxis);
        Quaternion rotation = Quaternion.CreateFromAxisAngle(rotationAxis, maximumAngle);
        return Vector3.Normalize(Vector3.Transform(origin, rotation));
    }

    private static Vector3 SmoothDirection(Vector3 current, Vector3 target, float amount)
    {
        Vector3 blended = Vector3.Lerp(current, target, amount);
        float lengthSquared = blended.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared <= Epsilon * Epsilon)
            return target;
        return Vector3.Normalize(blended);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    internal sealed class ActuatorCommand(ShipActuatorInstance actuator, ShipActuatorRuntimeState state)
    {
        public ShipActuatorInstance Actuator { get; private set; } = actuator;
        public ShipActuatorRuntimeState State { get; private set; } = state;
        public float DesiredThrottle { get; set; }
        public float DesiredWheelTorque { get; set; }
        public Vector3 DesiredDirection { get; set; } = actuator.ThrustDirection;
        public bool IsAutomaticBrakeCommand { get; set; }

        public void Reset(ShipActuatorInstance actuator, ShipActuatorRuntimeState state)
        {
            Actuator = actuator;
            State = state;
            DesiredThrottle = 0f;
            DesiredWheelTorque = 0f;
            DesiredDirection = actuator.ThrustDirection;
            IsAutomaticBrakeCommand = false;
        }
    }
}
