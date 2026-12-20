using System.Numerics;
using Engine.Entities;
using Engine.Structures;
using GameShared.Components;

namespace GameShared.Systems;

/// <summary>Лимит угловой скорости для положительного и отрицательного направления одной оси.</summary>
public readonly record struct DirectionalAngularSpeedLimit(float Positive, float Negative)
{
    public float Maximum => MathF.Max(Positive, Negative);

    public float Clamp(float value) => Math.Clamp(value, -Negative, Positive);
}

/// <summary>Предельная угловая скорость корабля по тангажу, рысканию и крену.</summary>
public readonly record struct ShipManeuveringStats(
    DirectionalAngularSpeedLimit Pitch,
    DirectionalAngularSpeedLimit Yaw,
    DirectionalAngularSpeedLimit Roll)
{
    public static ShipManeuveringStats None => default;

    /// <summary>Ограничивает локальную угловую скорость возможностями установленных двигателей.</summary>
    public Vector3 Clamp(Vector3 localAngularVelocity) => new(
        Pitch.Clamp(localAngularVelocity.X),
        Yaw.Clamp(localAngularVelocity.Y),
        Roll.Clamp(localAngularVelocity.Z));
}

/// <summary>
/// Простая оценка манёвренности по фактической компоновке исполнительных модулей.
/// Сопла дают момент через плечо r × F, маховики — напрямую по своей оси.
/// Тормозные сопла не считаются двигателями ориентации.
/// </summary>
public static class ShipManeuveringProfile
{
    private const float MaximumAngularSpeed = 1.2f;
    private const float AngularRateScale = 0.75f;
    private const float Epsilon = 1e-5f;

    public static ShipManeuveringStats Calculate(
        IReadOnlyList<ShipActuatorInstance> actuators,
        Vector3 centerOfMass,
        StructureInertiaTensor inertia,
        float fallbackTorque = 0f,
        float powerAvailability = 1f)
    {
        ArgumentNullException.ThrowIfNull(actuators);
        if (!IsFinite(centerOfMass))
            throw new ArgumentOutOfRangeException(nameof(centerOfMass));
        if (!float.IsFinite(fallbackTorque) || fallbackTorque < 0f)
            throw new ArgumentOutOfRangeException(nameof(fallbackTorque));
        if (!float.IsFinite(powerAvailability))
            throw new ArgumentOutOfRangeException(nameof(powerAvailability));

        Vector3 positiveTorque = Vector3.Zero;
        Vector3 negativeTorque = Vector3.Zero;

        foreach (ShipActuatorInstance actuator in actuators)
        {
            if (!float.IsFinite(actuator.MaximumThrust)
                || !float.IsFinite(actuator.MaximumTorque)
                || actuator.MaximumThrust < 0f
                || actuator.MaximumTorque < 0f
                || !IsFinite(actuator.Position)
                || !IsFinite(actuator.ThrustDirection)
                || !IsFinite(actuator.TorqueAxis))
                continue;

            if (actuator.Role == ShipActuatorRole.ReactionWheel)
            {
                // Маховик меняет знак создаваемого момента переключением направления вращения.
                Vector3 capacity = Vector3.Abs(actuator.TorqueAxis) * actuator.MaximumTorque;
                positiveTorque += capacity;
                negativeTorque += capacity;
                continue;
            }

            if (actuator.Role is not (
                ShipActuatorRole.MainEngine
                or ShipActuatorRole.ManeuveringThruster
                or ShipActuatorRole.AttitudeThruster
                or ShipActuatorRole.VectoringEngine
                or ShipActuatorRole.BrakeThruster)
                || actuator.MaximumThrust <= 0f)
                continue;

            float directionLengthSquared = actuator.ThrustDirection.LengthSquared();
            if (directionLengthSquared <= Epsilon * Epsilon)
                continue;

            Vector3 force = Vector3.Normalize(actuator.ThrustDirection) * actuator.MaximumThrust;
            Vector3 torque = Vector3.Cross(actuator.Position - centerOfMass, force);

            // Векторное сопло создаёт дополнительный диапазон момента при отклонении
            // направления тяги. Это расширяет скоростной предел, но не означает, что
            // двигатель поворачивает корабль без команды поступательного движения.
            if (actuator.Role == ShipActuatorRole.VectoringEngine
                && actuator.MaximumGimbalAngleDegrees > 0f)
            {
                float gimbalFraction = MathF.Sin(
                    Math.Clamp(actuator.MaximumGimbalAngleDegrees, 0f, 90f) * (MathF.PI / 180f));
                Vector3 lever = actuator.Position - centerOfMass;
                Vector3 envelope = new(
                    Vector3.Cross(lever, Vector3.UnitX).Length() * actuator.MaximumThrust * gimbalFraction,
                    Vector3.Cross(lever, Vector3.UnitY).Length() * actuator.MaximumThrust * gimbalFraction,
                    Vector3.Cross(lever, Vector3.UnitZ).Length() * actuator.MaximumThrust * gimbalFraction);
                positiveTorque += envelope;
                negativeTorque += envelope;
            }

            AddDirectionalCapacity(torque, ref positiveTorque, ref negativeTorque);
        }

        // Старые прототипы с maneuveringTorque остаются резервным приводом только
        // для тех направлений, где новые исполнительные модули не дают момента.
        AddFallbackIfMissing(ref positiveTorque.X, ref negativeTorque.X, fallbackTorque);
        AddFallbackIfMissing(ref positiveTorque.Y, ref negativeTorque.Y, fallbackTorque);
        AddFallbackIfMissing(ref positiveTorque.Z, ref negativeTorque.Z, fallbackTorque);

        float power = Math.Clamp(powerAvailability, 0f, 1f);
        return new ShipManeuveringStats(
            CreateAxisLimit(positiveTorque.X * power, negativeTorque.X * power, inertia.Ixx),
            CreateAxisLimit(positiveTorque.Y * power, negativeTorque.Y * power, inertia.Iyy),
            CreateAxisLimit(positiveTorque.Z * power, negativeTorque.Z * power, inertia.Izz));
    }

    private static DirectionalAngularSpeedLimit CreateAxisLimit(
        float positiveTorque,
        float negativeTorque,
        double momentOfInertia)
    {
        if (!double.IsFinite(momentOfInertia) || momentOfInertia <= 1e-6d)
            return default;

        float inertia = (float)Math.Min(momentOfInertia, float.MaxValue);
        return new DirectionalAngularSpeedLimit(
            CalculateRate(positiveTorque, inertia),
            CalculateRate(negativeTorque, inertia));
    }

    private static float CalculateRate(float torque, float momentOfInertia)
    {
        if (!float.IsFinite(torque) || torque <= 0f)
            return 0f;

        // sqrt(torque / inertia) даёт масштаб угловой скорости; коэффициент
        // сглаживает игровое значение, а общий cap сохраняет предсказуемое управление.
        float rate = MathF.Sqrt(torque / momentOfInertia) * AngularRateScale;
        return float.IsFinite(rate) ? Math.Clamp(rate, 0f, MaximumAngularSpeed) : MaximumAngularSpeed;
    }

    private static void AddDirectionalCapacity(
        Vector3 torque,
        ref Vector3 positive,
        ref Vector3 negative)
    {
        AddAxisCapacity(torque.X, ref positive.X, ref negative.X);
        AddAxisCapacity(torque.Y, ref positive.Y, ref negative.Y);
        AddAxisCapacity(torque.Z, ref positive.Z, ref negative.Z);
    }

    private static void AddAxisCapacity(float value, ref float positive, ref float negative)
    {
        if (value > 0f)
            positive += value;
        else if (value < 0f)
            negative -= value;
    }

    private static void AddFallbackIfMissing(
        ref float positive,
        ref float negative,
        float fallbackTorque)
    {
        if (positive <= Epsilon)
            positive = fallbackTorque;
        if (negative <= Epsilon)
            negative = fallbackTorque;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}

/// <summary>Прогнозируемое клиентом участие одного двигателя в текущем манёвре.</summary>
public readonly record struct ShipActuatorInfluence(
    long InstanceId,
    ShipActuatorRole Role,
    string Maneuver,
    float Activity);

/// <summary>
/// Небольшая визуальная заглушка: какие установленные блоки должны работать
/// при текущей команде. Это локальная оценка, а не серверная телеметрия.
/// </summary>
public readonly record struct ShipEngineFeedback(
    float TranslationActivity,
    float PitchActivity,
    float YawActivity,
    float RollActivity,
    IReadOnlyList<ShipActuatorInfluence> ActiveActuators)
{
    public static ShipEngineFeedback Empty => new(0f, 0f, 0f, 0f, Array.Empty<ShipActuatorInfluence>());
}

/// <summary>Рассчитывает визуальную активность двигателей по текущей команде игрока.</summary>
public static class ShipEngineFeedbackCalculator
{
    private const float ActivityThreshold = 0.05f;

    public static ShipEngineFeedback Calculate(
        IReadOnlyList<ShipActuatorInstance> actuators,
        Vector3 centerOfMass,
        ShipControlState input)
    {
        ArgumentNullException.ThrowIfNull(actuators);
        if (!input.IsValid)
            throw new ArgumentOutOfRangeException(nameof(input));

        Vector3 requestedTranslation = new(input.Strafe, input.Vertical, -input.Throttle);
        float translationLength = requestedTranslation.Length();
        float translationMagnitude = MathF.Min(translationLength, 1f);
        Vector3 translationDirection = translationLength > 1e-5f
            ? requestedTranslation / translationLength
            : Vector3.Zero;

        float translationActivity = 0f;
        float pitchActivity = 0f;
        float yawActivity = 0f;
        float rollActivity = 0f;
        var active = new List<ShipActuatorInfluence>();

        foreach (ShipActuatorInstance actuator in actuators)
        {
            float translation = 0f;
            float pitch = 0f;
            float yaw = 0f;
            float roll = 0f;
            float brake = 0f;

            if (actuator.Role is ShipActuatorRole.MainEngine
                or ShipActuatorRole.ManeuveringThruster
                or ShipActuatorRole.VectoringEngine)
            {
                translation = Math.Clamp(
                    Vector3.Dot(actuator.ThrustDirection, translationDirection) * translationMagnitude,
                    0f,
                    1f);
            }
            else if (actuator.Role == ShipActuatorRole.BrakeThruster)
            {
                brake = input.Brake;
            }

            Vector3 torque = Vector3.Zero;
            if (actuator.Role == ShipActuatorRole.ReactionWheel)
            {
                torque = actuator.TorqueAxis * actuator.MaximumTorque;
            }
            else if (actuator.Role is ShipActuatorRole.AttitudeThruster or ShipActuatorRole.ManeuveringThruster)
            {
                torque = Vector3.Cross(
                    actuator.Position - centerOfMass,
                    actuator.ThrustDirection * actuator.MaximumThrust);
            }
            else if (translation > ActivityThreshold
                && actuator.Role is (ShipActuatorRole.MainEngine or ShipActuatorRole.VectoringEngine))
            {
                // Основной/векторный двигатель создаёт момент как побочный эффект
                // только когда действительно включён для линейной тяги.
                torque = Vector3.Cross(
                    actuator.Position - centerOfMass,
                    actuator.ThrustDirection * actuator.MaximumThrust * translation);
            }

            pitch = AxisActivity(torque.X, input.Pitch);
            yaw = AxisActivity(torque.Y, input.Yaw);
            roll = AxisActivity(torque.Z, input.Roll);

            translationActivity = MathF.Max(translationActivity, MathF.Max(translation, brake));
            pitchActivity = MathF.Max(pitchActivity, pitch);
            yawActivity = MathF.Max(yawActivity, yaw);
            rollActivity = MathF.Max(rollActivity, roll);

            float activity = MathF.Max(
                MathF.Max(translation, brake),
                MathF.Max(pitch, MathF.Max(yaw, roll)));
            if (activity <= ActivityThreshold)
                continue;

            var maneuvers = new List<string>(4);
            if (translation > ActivityThreshold) maneuvers.Add("THRUST");
            if (brake > ActivityThreshold) maneuvers.Add("BRAKE");
            if (pitch > ActivityThreshold) maneuvers.Add("PITCH");
            if (yaw > ActivityThreshold) maneuvers.Add("YAW");
            if (roll > ActivityThreshold) maneuvers.Add("ROLL");

            active.Add(new ShipActuatorInfluence(
                actuator.InstanceId,
                actuator.Role,
                string.Join(" / ", maneuvers),
                activity));
        }

        ShipActuatorInfluence[] visible = active
            .OrderByDescending(item => item.Activity)
            .ThenBy(item => item.InstanceId)
            .Take(8)
            .ToArray();

        return new ShipEngineFeedback(
            translationActivity,
            pitchActivity,
            yawActivity,
            rollActivity,
            visible);
    }

    private static float AxisActivity(float torque, float command)
    {
        if (MathF.Abs(command) <= 1e-5f || !float.IsFinite(torque))
            return 0f;

        float alignedTorque = MathF.Sign(command) * torque;
        if (alignedTorque <= 0f)
            return 0f;

        return Math.Clamp(MathF.Abs(command), 0f, 1f);
    }
}
