using System.Numerics;
using Engine.Entities;
using Engine.Structures;

namespace GameShared.Components;

/// <summary>Авторитетная блочная конструкция корабля, принадлежащая ECS-сущности.</summary>
public sealed class ShipStructureComponent(BlockStructure structure) : IComponent
{
    private long _cachedGeometryRevision = long.MinValue;
    private ShipPropulsionStats _cachedPropulsionStats;
    private ShipThruster[] _cachedThrusters = [];
    private float _cachedPowerOutput;
    private float _cachedNonThrusterPowerDemand;

    public BlockStructure Structure { get; } =
        structure ?? throw new ArgumentNullException(nameof(structure));

    /// <summary>
    /// Возвращает агрегированные характеристики установленных модулей.
    /// Кэш пересчитывается только после изменения геометрии или здоровья блоков.
    /// </summary>
    public ShipPropulsionStats GetPropulsionStats()
    {
        long revision = Structure.GeometryRevision;
        if (_cachedGeometryRevision == revision)
            return _cachedPropulsionStats;

        double maxThrust = 0d;
        double maneuveringTorque = 0d;
        double powerDraw = 0d;
        double powerOutput = 0d;
        double nonThrusterPowerDemand = 0d;
        var thrusters = new List<ShipThruster>();

        foreach (var block in Structure.EnumerateSpatialBlocks())
        {
            // Отсоединённая от ядра группа уже не является частью управляемого корабля.
            if (!Structure.IsSpatialBlockConnected(block.InstanceId))
                continue;

            var definition = Structure.Registry.Find(block.Block.Id);
            if (definition is null || block.Block.Health == 0)
                continue;

            double maximumHealth = definition.GetMaximumHealth(block.Geometry.Dimensions);
            if (maximumHealth <= 0d)
                continue;

            double integrity = Math.Clamp(block.Block.Health / maximumHealth, 0d, 1d);
            if (integrity <= 0d)
                continue;

            // Модульные характеристики заданы на кубический метр и пропорциональны сохранившемуся материалу.
            double materialVolume = definition.ShapeGeometry.GetVolume(block.Geometry.Dimensions);
            double contribution = materialVolume * integrity;
            maxThrust += definition.MaxThrust * contribution;
            maneuveringTorque += definition.ManeuveringTorque * contribution;
            powerDraw += definition.PowerDraw * contribution;
            powerOutput += definition.PowerOutput * contribution;

            if (definition.MaxThrust > 0f)
            {
                // Сначала локальное направление прототипа поворачивается ориентацией конкретного блока.
                Vector3 direction = Vector3.Transform(
                    definition.ThrustDirection, block.Geometry.Orientation);
                float directionLengthSquared = direction.LengthSquared();
                if (float.IsFinite(directionLengthSquared) && directionLengthSquared > 1e-12f)
                {
                    thrusters.Add(new ShipThruster(
                        Vector3.Normalize(direction),
                        block.Geometry.Center,
                        ToFiniteFloat(definition.MaxThrust * contribution),
                        ToFiniteFloat(definition.PowerDraw * contribution)));
                }
            }
            else
            {
                // Не-двигательные потребители остаются базовой нагрузкой корабля.
                nonThrusterPowerDemand += definition.PowerDraw * contribution;
            }
        }

        _cachedPropulsionStats = new ShipPropulsionStats(
            ToFiniteFloat(maxThrust),
            ToFiniteFloat(maneuveringTorque),
            ToFiniteFloat(powerOutput),
            ToFiniteFloat(powerDraw));
        _cachedPowerOutput = _cachedPropulsionStats.PowerOutput;
        _cachedNonThrusterPowerDemand = ToFiniteFloat(nonThrusterPowerDemand);
        _cachedThrusters = thrusters.ToArray();
        _cachedGeometryRevision = revision;
        return _cachedPropulsionStats;
    }

    /// <summary>
    /// Рассчитывает суммарную силу установленных двигателей для локального управляющего вектора.
    /// Каждый двигатель создаёт силу только вдоль собственного направления; обратную тягу
    /// дают только модули, физически направленные в противоположную сторону.
    /// </summary>
    /// <summary>
    /// Совместимый helper: возвращает только линейную составляющую тяги.
    /// Для физической симуляции используйте GetAvailableThrustWrench, чтобы не терять момент силы.
    /// </summary>
    public Vector3 GetAvailableThrust(Vector3 requestedThrust) =>
        GetAvailableThrustWrench(requestedThrust).Force;

    /// <summary>
    /// Рассчитывает силу и момент от всех активных двигателей в локальных координатах корабля.
    /// Сила каждого двигателя прикладывается в центре его блока:
    /// M = (position - centerOfMass) × force.
    /// </summary>
    public ShipThrustWrench GetAvailableThrustWrench(Vector3 requestedThrust)
    {
        if (!IsFinite(requestedThrust))
            throw new ArgumentOutOfRangeException(nameof(requestedThrust));

        _ = GetPropulsionStats();
        float inputLengthSquared = requestedThrust.LengthSquared();
        if (!float.IsFinite(inputLengthSquared) || inputLengthSquared <= 1e-12f)
            return ShipThrustWrench.Zero;

        float inputLength = MathF.Sqrt(inputLengthSquared);
        float inputMagnitude = MathF.Min(inputLength, 1f);
        Vector3 requestedDirection = requestedThrust / inputLength;

        // Сначала считаем потребление только тех двигателей, которые реально
        // проецируются на текущую команду. Установленный, но не задействованный
        // боковой/вертикальный двигатель не расходует мощность впустую.
        double activePowerDemand = _cachedNonThrusterPowerDemand;
        foreach (ShipThruster thruster in _cachedThrusters)
        {
            float alignment = Vector3.Dot(thruster.Direction, requestedDirection);
            if (alignment > 1e-5f)
                activePowerDemand += thruster.PowerDraw * alignment * inputMagnitude;
        }

        float powerAvailability = activePowerDemand <= 1e-6d
            ? 1f
            : (float)Math.Clamp(_cachedPowerOutput / activePowerDemand, 0d, 1d);

        Vector3 totalForce = Vector3.Zero;
        Vector3 totalTorque = Vector3.Zero;
        Vector3 centerOfMass = Structure.Stats.CenterOfMass;

        foreach (ShipThruster thruster in _cachedThrusters)
        {
            float alignment = Vector3.Dot(thruster.Direction, requestedDirection);
            if (alignment <= 1e-5f)
                continue;

            float thrust = thruster.MaximumThrust
                * alignment
                * inputMagnitude
                * powerAvailability;
            Vector3 force = thruster.Direction * thrust;
            totalForce += force;

            // Положение приложения силы относительно центра масс создаёт/снимает вращение.
            Vector3 leverArm = thruster.Position - centerOfMass;
            totalTorque += Vector3.Cross(leverArm, force);
        }

        if (!IsFinite(totalForce) || !IsFinite(totalTorque))
            return ShipThrustWrench.Zero;

        return new ShipThrustWrench(totalForce, totalTorque);
    }

    private static float ToFiniteFloat(double value) =>
        (float)Math.Clamp(value, 0d, float.MaxValue);

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private readonly record struct ShipThruster(Vector3 Direction, Vector3 Position, float MaximumThrust, float PowerDraw);
}

/// <summary>Совокупная сила и момент активных двигателей в локальных осях корпуса.</summary>
public readonly record struct ShipThrustWrench(Vector3 Force, Vector3 Torque)
{
    public static ShipThrustWrench Zero => default;
}

/// <summary>Сводка силовых модулей всей конструкции корабля.</summary>
public readonly record struct ShipPropulsionStats(
    float MaximumThrust,
    float MaximumManeuveringTorque,
    float PowerOutput,
    float PowerDemand)
{
    /// <summary>Доля потребляемой мощности, обеспечиваемая реакторами.</summary>
    public float PowerAvailability => PowerDemand <= 1e-6f
        ? 1f
        : Math.Clamp(PowerOutput / PowerDemand, 0f, 1f);

    public float AvailableThrust => MaximumThrust * PowerAvailability;
    public float AvailableManeuveringTorque => MaximumManeuveringTorque * PowerAvailability;
}
