using System.Globalization;
using System.Numerics;
using Engine.Entities;
using Engine.Prototypes;
using Engine.World;
using GameShared.Components;

namespace GameShared.Content;

/// <summary>Регистрация фабрик игровых компонентов, доступных в YAML-прототипах.</summary>
public static class GameComponentFactories
{
    /// <summary>
    /// Создаёт реестр компонентов базовой игры и позволяет игровым модулям зарегистрировать дополнительные типы.
    /// Callback вызывается после встроенных регистраций, но до загрузки и проверки YAML.
    /// </summary>
    public static ComponentFactoryRegistry CreateDefault(Action<ComponentFactoryRegistry>? configure = null)
    {
        var registry = new ComponentFactoryRegistry();
        registry.Register("transform", CreateTransform);
        registry.Register("shipBlock", CreateShipBlock);
        registry.Register("shipActuator", CreateShipActuator);
        registry.Register("shipWeapon", CreateShipWeapon);
        registry.Register("combatEffect", CreateCombatEffect);
        registry.Register("physics", CreatePhysics);
        registry.Register("dynamicCollider", CreateDynamicCollider);
        registry.Register("shipControl", CreateShipControl);
        registry.Register("stationStorage", CreateStationStorage);
        configure?.Invoke(registry);
        return registry;
    }

    private static TransformComponent CreateTransform(IReadOnlyDictionary<string, string> properties)
    {
        var reader = new PropertyReader("transform", properties);
        var component = new TransformComponent();
        component.Position = reader.ReadVector3("position", Vector3.Zero);
        component.Scale = reader.ReadVector3("scale", Vector3.One);

        Vector3 euler = reader.ReadVector3("rotation", Vector3.Zero);
        component.Rotation = Quaternion.CreateFromYawPitchRoll(euler.Y, euler.X, euler.Z);
        reader.ThrowIfUnknown();
        return component;
    }

    private static ShipBlockComponent CreateShipBlock(IReadOnlyDictionary<string, string> properties)
    {
        var reader = new PropertyReader("shipBlock", properties);
        float mass = reader.Single("mass", 1f);
        ushort maxHealth = reader.UInt16("maxHealth", 20);
        bool isCore = reader.Boolean("isCore", false);
        bool buildable = reader.Boolean("buildable", true);
        Vector3 color = reader.ReadVector3("color", new Vector3(0.8f, 0.8f, 0.8f));
        int sortOrder = reader.Int32("sortOrder", 100);
        bool canResize = reader.Boolean("canResize", true);
        Vector3 defaultMinSize = canResize
            ? new Vector3(BlockDimensions.MinimumSupportedDimension)
            : Vector3.One;
        Vector3 defaultMaxSize = canResize
            ? new Vector3(BlockDimensions.MaximumSupportedDimension)
            : Vector3.One;
        Vector3 minSize = reader.ReadVector3("minSize", defaultMinSize);
        Vector3 maxSize = reader.ReadVector3("maxSize", defaultMaxSize);
        BlockShapeKind shape = reader.EnumValue("shape", BlockShapeKind.Box);
        float maxThrust = reader.Single("maxThrust", 0f);
        float maneuveringTorque = reader.Single("maneuveringTorque", 0f);
        float powerDraw = reader.Single("powerDraw", 0f);
        float powerOutput = reader.Single("powerOutput", 0f);
        Vector3 thrustDirection = reader.ReadVector3("thrustDirection", -Vector3.UnitZ);
        reader.ThrowIfUnknown();
        return new ShipBlockComponent(
            mass, maxHealth, isCore, buildable, color, sortOrder,
            canResize, minSize, maxSize, shape,
            maxThrust, maneuveringTorque, powerDraw, powerOutput, thrustDirection);
    }

    private static ShipActuatorComponent CreateShipActuator(IReadOnlyDictionary<string, string> properties)
    {
        var reader = new PropertyReader("shipActuator", properties);
        ShipActuatorRole role = reader.EnumValue("role", ShipActuatorRole.MainEngine);
        float maxThrust = reader.Single("maxThrust", 0f);
        Vector3 thrustDirection = reader.ReadVector3("thrustDirection", -Vector3.UnitZ);
        float maxTorque = reader.Single("maxTorque", 0f);
        Vector3 torqueDirection = reader.ReadVector3("torqueDirection", Vector3.UnitY);
        float powerDraw = reader.Single("powerDraw", 0f);
        float heatOutput = reader.Single("heatOutput", 0f);
        float responseTimeSeconds = reader.Single("responseTimeSeconds", 0f);
        float maxGimbalAngleDegrees = reader.Single("maxGimbalAngleDegrees", 0f);
        float maxAngularMomentum = reader.Single("maxAngularMomentum", 0f);
        int priority = reader.Int32("priority", 100);
        reader.ThrowIfUnknown();

        return new ShipActuatorComponent(
            role,
            maxThrust,
            thrustDirection,
            maxTorque,
            torqueDirection,
            powerDraw,
            heatOutput,
            responseTimeSeconds,
            maxGimbalAngleDegrees,
            maxAngularMomentum,
            priority);
    }

    private static ShipWeaponComponent CreateShipWeapon(IReadOnlyDictionary<string, string> properties)
    {
        var reader = new PropertyReader("shipWeapon", properties);
        float damage = reader.Single("damage", 10f);
        float range = reader.Single("range", 100f);
        float shotsPerSecond = reader.Single("shotsPerSecond", 2f);
        Vector3 muzzleDirection = reader.ReadVector3("muzzleDirection", -Vector3.UnitZ);
        Vector3 muzzleOffset = reader.ReadVector3("muzzleOffset", Vector3.Zero);
        float aimToleranceDegrees = reader.Single("aimToleranceDegrees", 180f);
        int group = reader.Int32("group", 1);
        float projectileSpeed = reader.Single("projectileSpeed", 120f);
        reader.ThrowIfUnknown();

        return new ShipWeaponComponent(
            damage, range, shotsPerSecond, muzzleDirection,
            muzzleOffset, aimToleranceDegrees, group, projectileSpeed);
    }

    private static CombatEffectComponent CreateCombatEffect(
        IReadOnlyDictionary<string, string> properties)
    {
        var reader = new PropertyReader("combatEffect", properties);
        CombatEffectKind kind = reader.EnumValue("kind", CombatEffectKind.MuzzleFlash);
        float lifetimeSeconds = reader.Single("lifetimeSeconds", 0.18f);
        reader.ThrowIfUnknown();
        return new CombatEffectComponent(kind, lifetimeSeconds);
    }

    private static DynamicColliderComponent CreateDynamicCollider(
        IReadOnlyDictionary<string, string> properties)
    {
        var reader = new PropertyReader("dynamicCollider", properties);
        float mass = reader.Single("mass", 100f);
        Vector3 dimensions = reader.ReadVector3("dimensions", new Vector3(2f));
        BlockShapeKind shape = reader.EnumValue("shape", BlockShapeKind.Box);
        reader.ThrowIfUnknown();

        return DynamicColliderComponent.CreateSingleShape(
            mass, shape, new BlockDimensions(dimensions));
    }

    private static PhysicsComponent CreatePhysics(IReadOnlyDictionary<string, string> properties)
    {
        var reader = new PropertyReader("physics", properties);
        float mass = reader.Single("mass", 1f);
        Vector3 linearVelocity = reader.ReadVector3("linearVelocity", Vector3.Zero);
        Vector3 angularVelocity = reader.ReadVector3("angularVelocity", Vector3.Zero);
        reader.ThrowIfUnknown();
        return new PhysicsComponent(mass, linearVelocity, angularVelocity);
    }

    private static StationStorageComponent CreateStationStorage(
        IReadOnlyDictionary<string, string> properties)
    {
        var reader = new PropertyReader("stationStorage", properties);
        int capacity = reader.Int32("capacity", StationStorageComponent.DefaultCapacity);
        reader.ThrowIfUnknown();
        return new StationStorageComponent(capacity);
    }

    private static ShipControlComponent CreateShipControl(IReadOnlyDictionary<string, string> properties)
    {
        var reader = new PropertyReader("shipControl", properties);
        reader.ThrowIfUnknown();
        return new ShipControlComponent();
    }

    private sealed class PropertyReader(string componentType, IReadOnlyDictionary<string, string> properties)
    {
        private readonly HashSet<string> _used = new(StringComparer.Ordinal);

        public Vector3 ReadVector3(string key, Vector3 fallback)
        {
            if (!TryRead(key, out string value))
                return fallback;

            string[] parts = value.Split(',');
            if (parts.Length != 3)
                throw Invalid(key, "ожидались три числа через запятую");

            return new Vector3(ParseFloat(parts[0], key), ParseFloat(parts[1], key), ParseFloat(parts[2], key));
        }

        public ushort UInt16(string key, ushort fallback)
        {
            if (!TryRead(key, out string value))
                return fallback;
            if (ushort.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort result))
                return result;
            throw Invalid(key, "ожидалось целое число от 0 до 65535");
        }

        public int Int32(string key, int fallback)
        {
            if (!TryRead(key, out string value))
                return fallback;
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result))
                return result;
            throw Invalid(key, "ожидалось целое число");
        }

        public float Single(string key, float fallback)
        {
            if (!TryRead(key, out string value))
                return fallback;
            return ParseFloat(value, key);
        }

        public bool Boolean(string key, bool fallback)
        {
            if (!TryRead(key, out string value))
                return fallback;
            if (bool.TryParse(value, out bool result))
                return result;
            throw Invalid(key, "ожидалось true или false");
        }

        public TEnum EnumValue<TEnum>(string key, TEnum fallback)
            where TEnum : struct, Enum
        {
            if (!TryRead(key, out string value))
                return fallback;
            if (Enum.TryParse(value, ignoreCase: true, out TEnum result)
                && Enum.IsDefined(result))
                return result;
            throw Invalid(key, $"ожидалась форма блока: {string.Join(", ", Enum.GetNames<TEnum>())}");
        }

        public void ThrowIfUnknown()
        {
            string? unknown = properties.Keys.FirstOrDefault(key => !_used.Contains(key));
            if (unknown is not null)
                throw Invalid(unknown, "неизвестное свойство");
        }

        private bool TryRead(string key, out string value)
        {
            if (properties.TryGetValue(key, out string? found))
            {
                _used.Add(key);
                if (found is null)
                    throw Invalid(key, "значение не может быть null");

                value = found;
                return true;
            }

            value = string.Empty;
            return false;
        }

        private static float ParseFloat(string value, string key)
        {
            if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float result)
                && float.IsFinite(result))
                return result;
            throw new FormatException($"В компоненте «{key}» ожидалось конечное число, получено «{value}».");
        }

        private FormatException Invalid(string key, string reason) =>
            new($"Некорректное свойство «{key}» компонента «{componentType}»: {reason}.");
    }
}
