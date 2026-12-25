using System.Numerics;

namespace Engine.Entities;

/// <summary>Назначение установленного исполнительного модуля корабля.</summary>
public enum ShipActuatorRole
{
    /// <summary>Основной двигатель для продолжительной поступательной тяги.</summary>
    MainEngine,
    /// <summary>Маневровое сопло/RCS для коррекции линейного движения.</summary>
    ManeuveringThruster,
    /// <summary>Небольшое сопло, используемое преимущественно для создания вращения.</summary>
    AttitudeThruster,
    /// <summary>Двигатель с ограниченным отклонением вектора тяги.</summary>
    VectoringEngine,
    /// <summary>Ретродвигатель/тормозное сопло, включаемое командой торможения.</summary>
    BrakeThruster,
    /// <summary>Моментный исполнительный модуль с запасом углового момента (маховик/гиродин).</summary>
    ReactionWheel
}

/// <summary>
/// Общие характеристики исполнительного модуля из YAML-прототипа.
/// Силовые характеристики заданы на кубический метр материала блока и масштабируются по объёму/целостности.
/// </summary>
[Engine.Entities.ComponentStatePolicyAttribute(Engine.Entities.ComponentStatePolicy.PrototypeData)]
public sealed class ShipActuatorComponent : IComponent
{
    public ShipActuatorComponent(
        ShipActuatorRole role,
        float maxThrust = 0f,
        Vector3? thrustDirection = null,
        float maxTorque = 0f,
        Vector3? torqueDirection = null,
        float powerDraw = 0f,
        float heatOutput = 0f,
        float responseTimeSeconds = 0f,
        float maxGimbalAngleDegrees = 0f,
        float maxAngularMomentum = 0f,
        int priority = 100)
    {
        if (!Enum.IsDefined(role))
            throw new ArgumentOutOfRangeException(nameof(role));
        ValidateNonNegative(maxThrust, nameof(maxThrust));
        ValidateNonNegative(maxTorque, nameof(maxTorque));
        ValidateNonNegative(powerDraw, nameof(powerDraw));
        ValidateNonNegative(heatOutput, nameof(heatOutput));
        ValidateNonNegative(responseTimeSeconds, nameof(responseTimeSeconds));
        ValidateNonNegative(maxAngularMomentum, nameof(maxAngularMomentum));
        ValidateNonNegative(maxGimbalAngleDegrees, nameof(maxGimbalAngleDegrees));
        if (maxGimbalAngleDegrees > 90f)
            throw new ArgumentOutOfRangeException(
                nameof(maxGimbalAngleDegrees), "Отклонение вектора тяги должно находиться в диапазоне 0..90 градусов.");
        if (priority < 0)
            throw new ArgumentOutOfRangeException(nameof(priority), "Приоритет должен быть неотрицательным; меньшая цифра означает более высокий приоритет.");

        Vector3 direction = NormalizeAxis(thrustDirection ?? -Vector3.UnitZ, nameof(thrustDirection));
        Vector3 torqueAxis = NormalizeAxis(torqueDirection ?? Vector3.UnitY, nameof(torqueDirection));

        switch (role)
        {
            case ShipActuatorRole.MainEngine:
            case ShipActuatorRole.ManeuveringThruster:
            case ShipActuatorRole.AttitudeThruster:
            case ShipActuatorRole.BrakeThruster:
                if (maxThrust <= 0f)
                    throw new ArgumentOutOfRangeException(nameof(maxThrust), $"Для роли {role} нужна положительная тяга.");
                if (maxGimbalAngleDegrees > 0f)
                    throw new ArgumentException("Отклонение сопла доступно только для VectoringEngine.", nameof(maxGimbalAngleDegrees));
                break;

            case ShipActuatorRole.VectoringEngine:
                if (maxThrust <= 0f)
                    throw new ArgumentOutOfRangeException(nameof(maxThrust), "Для VectoringEngine нужна положительная тяга.");
                if (maxGimbalAngleDegrees <= 0f)
                    throw new ArgumentOutOfRangeException(nameof(maxGimbalAngleDegrees), "VectoringEngine должен иметь ненулевой диапазон отклонения.");
                break;

            case ShipActuatorRole.ReactionWheel:
                if (maxThrust != 0f || maxTorque <= 0f || maxAngularMomentum <= 0f)
                    throw new ArgumentException(
                        "ReactionWheel не создаёт линейную тягу и требует положительные maxTorque и maxAngularMomentum.");
                if (maxGimbalAngleDegrees > 0f)
                    throw new ArgumentException("Маховик не имеет отклоняемого сопла.", nameof(maxGimbalAngleDegrees));
                break;
        }

        if (maxTorque > 0f && role != ShipActuatorRole.ReactionWheel)
            throw new ArgumentException("Прямой моментный привод пока зарезервирован для ReactionWheel; сопла создают момент через плечо r × F.", nameof(maxTorque));

        Role = role;
        MaxThrust = maxThrust;
        ThrustDirection = direction;
        MaxTorque = maxTorque;
        TorqueDirection = torqueAxis;
        PowerDraw = powerDraw;
        HeatOutput = heatOutput;
        ResponseTimeSeconds = responseTimeSeconds;
        MaxGimbalAngleDegrees = maxGimbalAngleDegrees;
        MaxAngularMomentum = maxAngularMomentum;
        Priority = priority;
    }

    public ShipActuatorRole Role { get; }
    public float MaxThrust { get; }
    public Vector3 ThrustDirection { get; }
    public float MaxTorque { get; }
    public Vector3 TorqueDirection { get; }
    public float PowerDraw { get; }
    public float HeatOutput { get; }
    public float ResponseTimeSeconds { get; }
    public float MaxGimbalAngleDegrees { get; }
    public float MaxAngularMomentum { get; }
    /// <summary>Меньшее значение означает более высокий приоритет питания/распределения команды.</summary>
    public int Priority { get; }

    /// <summary>Может ли модуль получать прямую команду линейного перемещения на текущем этапе симуляции.</summary>
    public bool SupportsDirectTranslation =>
        Role is ShipActuatorRole.MainEngine or ShipActuatorRole.ManeuveringThruster;

    /// <summary>Имеет ли модуль собственный моментный привод, а не только плечо от линейной силы.</summary>
    public bool ProducesDirectTorque => MaxTorque > 0f;

    private static Vector3 NormalizeAxis(Vector3 value, string parameterName)
    {
        float lengthSquared = value.LengthSquared();
        if (!IsFinite(value) || !float.IsFinite(lengthSquared) || lengthSquared < 1e-12f)
            throw new ArgumentOutOfRangeException(parameterName, "Ось должна быть конечным ненулевым вектором без переполнения.");
        return Vector3.Normalize(value);
    }

    private static void ValidateNonNegative(float value, string parameterName)
    {
        if (!float.IsFinite(value) || value < 0f)
            throw new ArgumentOutOfRangeException(parameterName, "Значение должно быть конечным неотрицательным числом.");
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
