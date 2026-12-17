using System.Globalization;
using System.Numerics;
using Engine.Entities;

namespace Engine.Prototypes;

/// <summary>Связь имени компонента в YAML с кодом, который создаёт его экземпляр.</summary>
public sealed class ComponentFactoryRegistry
{
    private readonly Dictionary<string, Func<IReadOnlyDictionary<string, string>, IComponent>> _factories =
        new(StringComparer.Ordinal);

    public void Register<TComponent>(string prototypeType,
        Func<IReadOnlyDictionary<string, string>, TComponent> factory)
        where TComponent : class, IComponent
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prototypeType);
        ArgumentNullException.ThrowIfNull(factory);
        if (!_factories.TryAdd(prototypeType, properties => factory(properties)))
            throw new InvalidOperationException($"Фабрика компонента «{prototypeType}» уже зарегистрирована.");
    }

    public IComponent Create(PrototypeComponentDefinition definition)
    {
        if (!_factories.TryGetValue(definition.Type, out var factory))
            throw new InvalidOperationException($"Не зарегистрирована фабрика компонента «{definition.Type}».");
        return factory(definition.Properties);
    }

    /// <summary>
    /// Проверяет каждый компонент каждого прототипа, включая абстрактные.
    /// Выявляет неизвестные типы, неизвестные свойства и некорректные значения до запуска игры.
    /// Фабрики компонентов должны создавать объекты без побочных эффектов.
    /// </summary>
    public void ValidateAll(PrototypeManager prototypes)
    {
        ArgumentNullException.ThrowIfNull(prototypes);

        foreach (string prototypeId in prototypes.Ids.Order(StringComparer.Ordinal))
        {
            PrototypeDefinition prototype = prototypes.Get(prototypeId);
            foreach (PrototypeComponentDefinition component in prototype.Components)
            {
                try
                {
                    _ = Create(component);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException
                    and not StackOverflowException
                    and not AccessViolationException)
                {
                    throw new InvalidDataException(
                        $"Ошибка в прототипе «{prototype.Id}», компоненте «{component.Type}»: {exception.Message}",
                        exception);
                }
            }
        }
    }

    /// <summary>Регистрирует компоненты, необходимые для прототипов корабельных блоков.</summary>
    public static ComponentFactoryRegistry CreateDefault()
    {
        var registry = new ComponentFactoryRegistry();
        registry.Register("transform", CreateTransform);
        registry.Register("shipBlock", CreateShipBlock);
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
        reader.ThrowIfUnknown();
        return new ShipBlockComponent(mass, maxHealth, isCore, buildable, color, sortOrder);
    }

    private sealed class PropertyReader(string componentType, IReadOnlyDictionary<string, string> properties)
    {
        private readonly HashSet<string> _used = new(StringComparer.Ordinal);

        public Vector3 ReadVector3(string key, Vector3 fallback)
        {
            if (!TryRead(key, out string? value))
                return fallback;

            string[] parts = value.Split(',');
            if (parts.Length != 3)
                throw Invalid(key, "ожидались три числа через запятую");

            return new Vector3(ParseFloat(parts[0], key), ParseFloat(parts[1], key), ParseFloat(parts[2], key));
        }

        public ushort UInt16(string key, ushort fallback)
        {
            if (!TryRead(key, out string? value))
                return fallback;
            if (ushort.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort result))
                return result;
            throw Invalid(key, "ожидалось целое число от 0 до 65535");
        }

        public int Int32(string key, int fallback)
        {
            if (!TryRead(key, out string? value))
                return fallback;
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result))
                return result;
            throw Invalid(key, "ожидалось целое число");
        }

        public float Single(string key, float fallback)
        {
            if (!TryRead(key, out string? value))
                return fallback;
            return ParseFloat(value, key);
        }

        public bool Boolean(string key, bool fallback)
        {
            if (!TryRead(key, out string? value))
                return fallback;
            if (bool.TryParse(value, out bool result))
                return result;
            throw Invalid(key, "ожидалось true или false");
        }

        public void ThrowIfUnknown()
        {
            string? unknown = properties.Keys.FirstOrDefault(key => !_used.Contains(key));
            if (unknown is not null)
                throw Invalid(unknown, "неизвестное свойство");
        }

        private bool TryRead(string key, out string? value)
        {
            if (properties.TryGetValue(key, out string? found))
            {
                _used.Add(key);
                value = found;
                return true;
            }

            value = null;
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
