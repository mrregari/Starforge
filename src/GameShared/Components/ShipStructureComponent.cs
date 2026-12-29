using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Numerics;
using Engine.Entities;
using Engine.Parameters;
using Engine.Structures;
using Engine.World;
using GameShared.Systems;

namespace GameShared.Components;

/// <summary>Авторитетная блочная конструкция корабля, принадлежащая ECS-сущности.</summary>
[Engine.Entities.ComponentStatePolicyAttribute(Engine.Entities.ComponentStatePolicy.RuntimeState | Engine.Entities.ComponentStatePolicy.Replicated | Engine.Entities.ComponentStatePolicy.Persisted)]
public sealed class ShipStructureComponent(BlockStructure structure) : IComponent
{
    public const string ShipWeaponGroupParameterName = "shipWeapon.group.override";
    private long _cachedGeometryRevision = long.MinValue;
    private long _cachedCollisionProxyRevision = long.MinValue;
    private BlockInstanceGeometry _cachedCollisionProxy;
    private bool _cachedHasCollisionProxy;
    private ShipPropulsionStats _cachedPropulsionStats;
    private ShipThruster[] _cachedThrusters = [];
    private ShipActuatorInstance[] _cachedActuators = [];
    private ReadOnlyCollection<ShipActuatorInstance> _cachedActuatorView =
        Array.AsReadOnly(Array.Empty<ShipActuatorInstance>());
    private readonly HashSet<long> _cachedActuatorIds = [];
    private readonly List<long> _staleActuatorIds = [];
    private float _cachedPowerOutput;
    private float _cachedNonThrusterPowerDemand;
    private readonly Dictionary<long, ShipActuatorRuntimeState> _actuatorRuntimeStates = new();
    private ShipActuatorAllocator.ActuatorCommand[] _actuatorCommandBuffer = [];
    private long _cachedWeaponGeometryRevision = long.MinValue;
    private ShipWeaponInstance[] _cachedWeapons = [];
    private ReadOnlyCollection<ShipWeaponInstance> _cachedWeaponView =
        Array.AsReadOnly(Array.Empty<ShipWeaponInstance>());
    private readonly Dictionary<long, long> _weaponReadyAtTimestamp = new();
    private readonly List<long> _staleWeaponIds = [];

    /// <summary>Фактическая мощность, потреблённая исполнительными модулями за последний шаг.</summary>
    public float LastActuatorPowerDraw { get; private set; }

    /// <summary>Тепло, выделенное исполнительными модулями за последний шаг; накопление и охлаждение подключаются отдельно.</summary>
    public float LastActuatorHeatGenerated { get; private set; }

    public BlockStructure Structure { get; } =
        structure ?? throw new ArgumentNullException(nameof(structure));

    /// <summary>
    /// Возвращает единый консервативный коллайдер корабля в локальных координатах.
    /// Габариты пересчитываются только после изменения геометрии/здоровья конструкции.
    /// </summary>
    public bool TryGetCollisionProxy(out BlockInstanceGeometry geometry)
    {
        long revision = Structure.GeometryRevision;
        if (_cachedCollisionProxyRevision != revision)
        {
            Vector3 minimum = new(float.PositiveInfinity);
            Vector3 maximum = new(float.NegativeInfinity);
            bool hasGeometry = false;

            foreach (SpatialBlock block in Structure.EnumerateSpatialBlocks())
            {
                if (block.Block.Health == 0
                    || !Structure.IsSpatialBlockConnected(block.InstanceId))
                {
                    continue;
                }

                BlockDefinition? definition = Structure.Registry.Find(block.Block.Id);
                if (definition is null)
                    continue;

                (Vector3 blockMinimum, Vector3 blockMaximum) =
                    Structure.GetSpatialBlockShape(block).GetAxisAlignedBounds(block.Geometry);
                minimum = Vector3.Min(minimum, blockMinimum);
                maximum = Vector3.Max(maximum, blockMaximum);
                hasGeometry = true;
            }

            if (hasGeometry)
            {
                Vector3 dimensions = Vector3.Max(
                    maximum - minimum,
                    new Vector3(0.001f));
                _cachedCollisionProxy = new BlockInstanceGeometry(
                    (minimum + maximum) * 0.5f,
                    new BlockDimensions(dimensions),
                    Quaternion.Identity);
                _cachedHasCollisionProxy = _cachedCollisionProxy.IsValid;
            }
            else
            {
                _cachedCollisionProxy = default;
                _cachedHasCollisionProxy = false;
            }

            _cachedCollisionProxyRevision = revision;
        }

        geometry = _cachedCollisionProxy;
        return _cachedHasCollisionProxy;
    }

    /// <summary>
    /// Возвращает установленные исполнительные модули в локальных координатах корабля.
    /// Направления уже повёрнуты ориентацией конкретных OBB-экземпляров.
    /// </summary>
    public IReadOnlyList<ShipActuatorInstance> GetActuators()
    {
        _ = GetPropulsionStats();
        return _cachedActuatorView;
    }

    /// <summary>
    /// Возвращает установленные оружейные модули в локальных координатах корабля.
    /// Положение и направление дула вычисляются из геометрии конкретного экземпляра блока.
    /// </summary>
    public IReadOnlyList<ShipWeaponInstance> GetWeapons()
    {
        long revision = Structure.GeometryRevision;
        if (_cachedWeaponGeometryRevision == revision)
            return _cachedWeaponView;

        var weapons = new List<ShipWeaponInstance>();
        foreach (SpatialBlock block in Structure.EnumerateSpatialBlocks())
        {
            if (!Structure.IsSpatialBlockConnected(block.InstanceId) || block.Block.Health == 0)
                continue;

            BlockDefinition? definition = Structure.Registry.Find(block.Block.Id);
            ShipWeaponComponent? profile = definition?.Weapon;
            if (profile is null)
                continue;

            Vector3 muzzlePosition = block.Geometry.ToStructurePoint(profile.MuzzleOffset);
            Vector3 muzzleDirection = Vector3.Transform(profile.MuzzleDirection, block.Geometry.Orientation);
            float directionLengthSquared = muzzleDirection.LengthSquared();
            if (!IsFinite(muzzlePosition)
                || !IsFinite(muzzleDirection)
                || !float.IsFinite(directionLengthSquared)
                || directionLengthSquared < 1e-12f)
            {
                continue;
            }

            int weaponGroup = profile.Group;
            if (Structure.TryGetSpatialBlockParameter(
                    block.InstanceId, ShipWeaponGroupParameterName, out ParameterValue groupOverride)
                && groupOverride.Type == ParameterType.Number)
            {
                double configuredGroup = groupOverride.AsNumber();
                if (double.IsFinite(configuredGroup)
                    && configuredGroup >= 1d
                    && configuredGroup <= 9d
                    && configuredGroup == Math.Truncate(configuredGroup))
                {
                    weaponGroup = (int)configuredGroup;
                }
            }

            weapons.Add(new ShipWeaponInstance(
                block.InstanceId,
                weaponGroup,
                muzzlePosition,
                Vector3.Normalize(muzzleDirection),
                profile.Damage,
                profile.Range,
                profile.ShotsPerSecond,
                profile.MinimumAimDot,
                profile.AimToleranceDegrees,
                profile.ProjectileSpeed));
        }

        weapons.Sort(static (first, second) => first.InstanceId.CompareTo(second.InstanceId));
        _cachedWeapons = weapons.ToArray();
        _cachedWeaponView = Array.AsReadOnly(_cachedWeapons);

        _staleWeaponIds.Clear();
        foreach (long runtimeId in _weaponReadyAtTimestamp.Keys)
        {
            if (!_cachedWeapons.Any(weapon => weapon.InstanceId == runtimeId))
                _staleWeaponIds.Add(runtimeId);
        }

        foreach (long staleId in _staleWeaponIds)
            _weaponReadyAtTimestamp.Remove(staleId);

        _cachedWeaponGeometryRevision = revision;
        return _cachedWeaponView;
    }

    /// <summary>
    /// Резервирует cooldown и возвращает все готовые орудия выбранной группы, способные
    /// выстрелить в серверную точку прицеливания. Вызывается сервером под simulation lock.
    /// </summary>
    public bool TryConsumeWeaponSalvo(
        int group,
        Vector3 localAimPoint,
        long timestamp,
        out ShipWeaponShot[] selectedShots)
    {
        selectedShots = [];
        if (group is < 1 or > 9 || !IsFinite(localAimPoint))
            return false;

        IReadOnlyList<ShipWeaponInstance> weapons = GetWeapons();
        if (weapons.Count == 0)
            return false;

        var readyShots = new List<ShipWeaponShot>();
        foreach (ShipWeaponInstance weapon in weapons)
        {
            if (weapon.Group != group)
                continue;

            // Every weapon converges from its own muzzle to the authoritative aim point.
            Vector3 muzzleToAimPoint = localAimPoint - weapon.MuzzlePosition;
            float aimLengthSquared = muzzleToAimPoint.LengthSquared();
            if (!float.IsFinite(aimLengthSquared)
                || aimLengthSquared < 1e-12f
                || aimLengthSquared > weapon.Range * weapon.Range)
            {
                continue;
            }

            Vector3 candidateDirection = muzzleToAimPoint / MathF.Sqrt(aimLengthSquared);
            if (Vector3.Dot(weapon.MuzzleDirection, candidateDirection) + 1e-6f < weapon.MinimumAimDot)
                continue;

            if (_weaponReadyAtTimestamp.TryGetValue(weapon.InstanceId, out long readyAt)
                && timestamp < readyAt)
            {
                continue;
            }

            readyShots.Add(new ShipWeaponShot(weapon, candidateDirection));
        }

        if (readyShots.Count == 0)
            return false;

        // Reserve cooldowns only after the complete eligible salvo has been determined.
        foreach (ShipWeaponShot shot in readyShots)
        {
            long cooldownTicks = Math.Max(
                1L,
                (long)Math.Ceiling(Stopwatch.Frequency / (double)shot.Weapon.ShotsPerSecond));
            long nextReady = timestamp > long.MaxValue - cooldownTicks
                ? long.MaxValue
                : timestamp + cooldownTicks;
            _weaponReadyAtTimestamp[shot.Weapon.InstanceId] = nextReady;
        }

        selectedShots = readyShots.ToArray();
        return true;
    }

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
        var actuators = new List<ShipActuatorInstance>();

        foreach (var block in Structure.EnumerateSpatialBlocks())
        {
            // Отсоединённая от ядра группа уже не является частью управляемого корабля.
            if (!Structure.IsSpatialBlockConnected(block.InstanceId))
                continue;

            var definition = Structure.Registry.Find(block.Block.Id);
            if (definition is null || block.Block.Health == 0)
                continue;

            double maximumHealth = definition.GetMaximumHealth(block.Geometry.Dimensions, block.ShapeOverride);
            if (maximumHealth <= 0d)
                continue;

            double integrity = Math.Clamp(block.Block.Health / maximumHealth, 0d, 1d);
            if (integrity <= 0d)
                continue;

            // Модульные характеристики заданы на кубический метр и пропорциональны сохранившемуся материалу.
            double materialVolume = Structure.GetSpatialBlockShape(block).GetVolume(block.Geometry.Dimensions);
            double contribution = materialVolume * integrity;
            maxThrust += definition.MaxThrust * contribution;
            maneuveringTorque += definition.ManeuveringTorque * contribution;
            powerDraw += definition.PowerDraw * contribution;
            powerOutput += definition.PowerOutput * contribution;

            if (definition.Actuator is { } actuator)
            {
                Vector3 direction = Vector3.Transform(actuator.ThrustDirection, block.Geometry.Orientation);
                Vector3 torqueAxis = Vector3.Transform(actuator.TorqueDirection, block.Geometry.Orientation);
                if (actuator.MaxThrust > 0f)
                {
                    float directionLengthSquared = direction.LengthSquared();
                    if (!float.IsFinite(directionLengthSquared) || directionLengthSquared <= 1e-12f)
                        continue;
                    direction = Vector3.Normalize(direction);
                }
                if (actuator.MaxTorque > 0f)
                {
                    float torqueLengthSquared = torqueAxis.LengthSquared();
                    if (!float.IsFinite(torqueLengthSquared) || torqueLengthSquared <= 1e-12f)
                        continue;
                    torqueAxis = Vector3.Normalize(torqueAxis);
                }

                actuators.Add(new ShipActuatorInstance(
                    block.InstanceId,
                    actuator.Role,
                    block.Geometry.Center,
                    direction,
                    ToFiniteFloat(actuator.MaxThrust * contribution),
                    torqueAxis,
                    ToFiniteFloat(actuator.MaxTorque * contribution),
                    ToFiniteFloat(actuator.PowerDraw * contribution),
                    ToFiniteFloat(actuator.HeatOutput * contribution),
                    actuator.ResponseTimeSeconds,
                    actuator.MaxGimbalAngleDegrees,
                    ToFiniteFloat(actuator.MaxAngularMomentum * contribution),
                    actuator.Priority));

                // Прямое распределение команды перемещения на этом этапе поддерживает
                // основные и маневровые двигатели. Остальные роли уже доступны в общем
                // инвентаре и подключаются к отдельным allocator-командам следующим этапом.
                if (actuator.SupportsDirectTranslation && actuator.MaxThrust > 0f)
                {
                    thrusters.Add(new ShipThruster(
                        direction,
                        block.Geometry.Center,
                        ToFiniteFloat(actuator.MaxThrust * contribution),
                        ToFiniteFloat(actuator.PowerDraw * contribution)));
                }
            }
            else if (definition.PowerDraw > 0f)
            {
                // Старые не-исполнительные потребители остаются базовой нагрузкой корабля.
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

        // Состав и приоритеты модулей меняются только при обновлении GeometryRevision.
        // Сортируем один раз здесь, а не в каждом fixed tick симуляции.
        actuators.Sort(static (first, second) =>
        {
            int comparison = first.Priority.CompareTo(second.Priority);
            return comparison != 0
                ? comparison
                : first.InstanceId.CompareTo(second.InstanceId);
        });
        _cachedActuators = actuators.ToArray();
        _cachedActuatorView = Array.AsReadOnly(_cachedActuators);

        // Состояния уже удалённых/отсоединённых исполнительных модулей очищаются
        // при смене геометрии, а не в горячем цикле allocator.
        _cachedActuatorIds.Clear();
        foreach (ShipActuatorInstance actuator in _cachedActuators)
            _cachedActuatorIds.Add(actuator.InstanceId);

        _staleActuatorIds.Clear();
        foreach (long runtimeId in _actuatorRuntimeStates.Keys)
        {
            if (!_cachedActuatorIds.Contains(runtimeId))
                _staleActuatorIds.Add(runtimeId);
        }

        foreach (long staleId in _staleActuatorIds)
            _actuatorRuntimeStates.Remove(staleId);

        _cachedGeometryRevision = revision;
        return _cachedPropulsionStats;
    }

    /// <summary>
    /// Возвращает размерные пределы поворота и небольшой бонус от установленных приводов.
    /// Базовая управляемость рассчитывается из тензора инерции и полной массы корпуса.
    /// </summary>
    public ShipManeuveringStats GetManeuveringStats()
    {
        ShipPropulsionStats propulsion = GetPropulsionStats();
        return ShipManeuveringProfile.Calculate(
            _cachedActuators,
            Structure.Stats.CenterOfMass,
            Structure.Stats.InertiaTensor,
            propulsion.MaximumManeuveringTorque,
            propulsion.PowerAvailability,
            Structure.Stats.TotalMass);
    }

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

    /// <summary>
    /// Выполняет один авторитетный шаг распределения 6DOF-команды между установленными модулями.
    /// Линейная скорость передаётся в локальных координатах корпуса.
    /// </summary>
    public ShipThrustWrench SimulateActuators(
        ShipControlState input,
        Vector3 localLinearVelocity,
        float deltaSeconds,
        float mass)
    {
        if (!input.IsValid)
            throw new ArgumentOutOfRangeException(nameof(input));
        if (!IsFinite(localLinearVelocity))
            throw new ArgumentOutOfRangeException(nameof(localLinearVelocity));
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));
        if (!float.IsFinite(mass) || mass <= 0f)
            throw new ArgumentOutOfRangeException(nameof(mass));
        if (deltaSeconds == 0f)
            return ShipThrustWrench.Zero;

        ShipPropulsionStats propulsion = GetPropulsionStats();
        float availablePower = MathF.Max(0f, _cachedPowerOutput - _cachedNonThrusterPowerDemand);
        if (_actuatorCommandBuffer.Length < _cachedActuators.Length)
            _actuatorCommandBuffer = new ShipActuatorAllocator.ActuatorCommand[_cachedActuators.Length];

        ShipActuatorAllocationResult allocation = ShipActuatorAllocator.Allocate(
            _cachedActuators,
            Structure.Stats.CenterOfMass,
            input,
            localLinearVelocity,
            deltaSeconds,
            mass,
            availablePower,
            propulsion.AvailableManeuveringTorque,
            _actuatorRuntimeStates,
            _actuatorCommandBuffer);

        LastActuatorPowerDraw = allocation.PowerConsumed;
        LastActuatorHeatGenerated = allocation.HeatGenerated;
        return allocation.Wrench;
    }

    private static float ToFiniteFloat(double value) =>
        (float)Math.Clamp(value, 0d, float.MaxValue);

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private readonly record struct ShipThruster(Vector3 Direction, Vector3 Position, float MaximumThrust, float PowerDraw);
}

/// <summary>Состояние исполнительного модуля, установленного на конкретный экземпляр блока.</summary>
public readonly record struct ShipActuatorInstance(
    long InstanceId,
    ShipActuatorRole Role,
    Vector3 Position,
    Vector3 ThrustDirection,
    float MaximumThrust,
    Vector3 TorqueAxis,
    float MaximumTorque,
    float PowerDraw,
    float HeatOutput,
    float ResponseTimeSeconds,
    float MaximumGimbalAngleDegrees,
    float MaximumAngularMomentum,
    int Priority)
{
    public bool SupportsDirectTranslation =>
        Role is ShipActuatorRole.MainEngine or ShipActuatorRole.ManeuveringThruster;

    public bool ProducesDirectTorque => MaximumTorque > 0f;
}

/// <summary>Один установленный экземпляр оружия с рассчитанной точкой и осью дула.</summary>
public readonly record struct ShipWeaponInstance(
    long InstanceId,
    int Group,
    Vector3 MuzzlePosition,
    Vector3 MuzzleDirection,
    float Damage,
    float Range,
    float ShotsPerSecond,
    float MinimumAimDot,
    float AimToleranceDegrees,
    float ProjectileSpeed);

/// <summary>Одно орудие, включённое в текущий серверный залп.</summary>
public readonly record struct ShipWeaponShot(
    ShipWeaponInstance Weapon,
    Vector3 LocalDirection);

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
