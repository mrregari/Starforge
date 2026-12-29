using System.Numerics;
using Engine.Entities;
using Engine.Prototypes;
using Engine.World;

namespace Engine.Structures;

/// <summary>
/// Тип блока, собранный из прототипа. Числовой <see cref="Id"/> это номер в сетке блоков, он назначается при загрузке
/// и может отличаться между запусками, если набор модов изменился. Постоянным идентификатором блока служит <see cref="PrototypeId"/>
/// (его и нужно хранить в сохранениях).
/// </summary>
public sealed class BlockDefinition
{
    internal BlockDefinition(
        ushort id,
        string prototypeId,
        string name,
        ShipBlockComponent data,
        ShipActuatorComponent? actuator,
        ShipWeaponComponent? weapon)
    {
        if (actuator is not null && (data.MaxThrust > 0f || data.PowerDraw > 0f))
            throw new InvalidDataException(
                $"Прототип «{prototypeId}» одновременно задаёт тягу/потребление в shipBlock и shipActuator. Перенесите эти свойства в shipActuator.");
        Id = id;
        PrototypeId = prototypeId;
        Name = name;
        Mass = data.Mass;
        MaxHealth = data.MaxHealth;
        IsCore = data.IsCore;
        Buildable = data.Buildable && !data.IsCore;
        Color = data.Color;
        SortOrder = data.SortOrder;
        CanResize = data.CanResize;
        MinimumSize = data.MinimumSize;
        MaximumSize = data.MaximumSize;
        Shape = data.Shape;
        ShapeGeometry = ConvexBlockShapeLibrary.Get(data.Shape);

        // Старые прототипы с maxThrust автоматически получают MainEngine-профиль.
        // Это позволяет мигрировать определения постепенно, без поломки сохранённых кораблей и модов.
        Actuator = actuator ?? (data.MaxThrust > 0f
            ? new ShipActuatorComponent(
                ShipActuatorRole.MainEngine,
                maxThrust: data.MaxThrust,
                thrustDirection: data.ThrustDirection,
                powerDraw: data.PowerDraw)
            : null);
        MaxThrust = Actuator?.MaxThrust ?? data.MaxThrust;
        ManeuveringTorque = data.ManeuveringTorque;
        PowerDraw = Actuator?.PowerDraw ?? data.PowerDraw;
        PowerOutput = data.PowerOutput;
        ThrustDirection = Actuator?.ThrustDirection ?? data.ThrustDirection;
        Weapon = weapon;
    }

    public ushort Id { get; }
    public string PrototypeId { get; }
    public string Name { get; }
    public float Mass { get; }
    public ushort MaxHealth { get; }
    public bool IsCore { get; }
    public bool Buildable { get; }
    public Vector3 Color { get; }
    public int SortOrder { get; }
    public bool CanResize { get; }
    public Vector3 MinimumSize { get; }
    public Vector3 MaximumSize { get; }
    public BlockShapeKind Shape { get; }
    public ConvexBlockShape ShapeGeometry { get; }
    /// <summary>Нормализованный профиль исполнительного модуля; null для обычных блоков и реакторов.</summary>
    public ShipActuatorComponent? Actuator { get; }
    public float MaxThrust { get; }
    public float ManeuveringTorque { get; }
    public float PowerDraw { get; }
    public float PowerOutput { get; }
    public Vector3 ThrustDirection { get; }

    /// <summary>Оружейный профиль; null для обычных блоков.</summary>
    public ShipWeaponComponent? Weapon { get; }

    /// <summary>Максимальная прочность экземпляра с учётом фактического объёма его convex-формы.</summary>
    public ushort GetMaximumHealth(BlockDimensions dimensions) =>
        GetMaximumHealth(dimensions, null);

    /// <summary>Максимальная прочность с учётом фактической convex-формы экземпляра.</summary>
    public ushort GetMaximumHealth(BlockDimensions dimensions, BlockShapeKind? shapeOverride)
    {
        if (!dimensions.IsValid)
            throw new ArgumentOutOfRangeException(nameof(dimensions));
        if (shapeOverride is { } kind && !Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(shapeOverride));

        ConvexBlockShape shape = shapeOverride is { } overrideKind
            ? ConvexBlockShapeLibrary.Get(overrideKind)
            : ShapeGeometry;
        double scaled = Math.Round(
            MaxHealth * shape.GetVolume(dimensions),
            MidpointRounding.AwayFromZero);
        return (ushort)Math.Clamp(scaled, 1d, ushort.MaxValue);
    }

    /// <summary>Проверяет, допустим ли физический размер экземпляра для этого прототипа.</summary>
    public bool AllowsSize(Vector3 size) =>
        BlockDimensions.IsSupported(size)
        && size.X >= MinimumSize.X && size.Y >= MinimumSize.Y && size.Z >= MinimumSize.Z
        && size.X <= MaximumSize.X && size.Y <= MaximumSize.Y && size.Z <= MaximumSize.Z;
}

/// <summary>
/// Справочник типов блоков. Строится из всех загруженных прототипов, у которых есть компонент shipBlock
/// (абстрактные прототипы пропускаются). Числовые Id назначаются подряд, начиная с 1, в порядке идентификаторов прототипов,
/// поэтому два прототипа никогда не получат одинаковый номер, в том числе блоки из модов.
/// </summary>
public sealed class BlockRegistry
{
    private readonly BlockDefinition[] _byId;
    private readonly Dictionary<string, BlockDefinition> _byPrototype;

    private BlockRegistry(BlockDefinition[] byId, Dictionary<string, BlockDefinition> byPrototype)
    {
        _byId = byId;
        _byPrototype = byPrototype;

        All = byId.Where(definition => definition is not null).ToArray();
        Buildable = All.Where(definition => definition.Buildable)
            .OrderBy(definition => definition.SortOrder)
            .ThenBy(definition => definition.PrototypeId, StringComparer.Ordinal)
            .ToArray();

        DefaultCore = All.Where(definition => definition.IsCore)
            .OrderBy(definition => definition.SortOrder)
            .ThenBy(definition => definition.PrototypeId, StringComparer.Ordinal)
            .FirstOrDefault()
            ?? throw new InvalidOperationException(
                "Не найден ни один блок-ядро (shipBlock с isCore: true). Структуре нужен мостик.");
    }

    /// <summary>Все типы блоков, по возрастанию Id.</summary>
    public IReadOnlyList<BlockDefinition> All { get; }

    /// <summary>Типы блоков, которые игрок может ставить, в порядке sortOrder.</summary>
    public IReadOnlyList<BlockDefinition> Buildable { get; }

    /// <summary>Блок-ядро по умолчанию (мостик).</summary>
    public BlockDefinition DefaultCore { get; }

    public static BlockRegistry Build(PrototypeManager prototypes, ComponentFactoryRegistry components)
    {
        ArgumentNullException.ThrowIfNull(prototypes);
        ArgumentNullException.ThrowIfNull(components);

        var found = new List<(string Id, string Name, ShipBlockComponent Data, ShipActuatorComponent? Actuator, ShipWeaponComponent? Weapon)>();
        foreach (string id in prototypes.Ids.Order(StringComparer.Ordinal))
        {
            var prototype = prototypes.Get(id);
            if (prototype.IsAbstract)
                continue;

            var definition = prototype.Components.FirstOrDefault(component => component.Type == "shipBlock");
            var actuatorDefinition = prototype.Components.FirstOrDefault(component => component.Type == "shipActuator");
            var weaponDefinition = prototype.Components.FirstOrDefault(component => component.Type == "shipWeapon");
            if (definition is null)
            {
                if (actuatorDefinition is not null)
                    throw new InvalidDataException(
                        $"Прототип «{prototype.Id}» задаёт shipActuator без обязательного shipBlock.");
                if (weaponDefinition is not null)
                    throw new InvalidDataException(
                        $"Прототип «{prototype.Id}» задаёт shipWeapon без обязательного shipBlock.");
                continue;
            }

            var data = (ShipBlockComponent)components.Create(definition);
            var actuator = actuatorDefinition is null
                ? null
                : (ShipActuatorComponent)components.Create(actuatorDefinition);
            var weapon = weaponDefinition is null
                ? null
                : (ShipWeaponComponent)components.Create(weaponDefinition);
            found.Add((prototype.Id, prototype.Name ?? prototype.Id, data, actuator, weapon));
        }

        if (found.Count == 0)
            throw new InvalidOperationException("Не найден ни один прототип блока (компонент shipBlock).");
        if (found.Count > ushort.MaxValue)
            throw new InvalidOperationException("Слишком много типов блоков для 16-битного Id.");

        var byId = new BlockDefinition[found.Count + 1]; // индекс 0 занят воздухом и остаётся пустым
        var byPrototype = new Dictionary<string, BlockDefinition>(StringComparer.Ordinal);
        for (int i = 0; i < found.Count; i++)
        {
            var (id, name, data, actuator, weapon) = found[i];
            var definition = new BlockDefinition((ushort)(i + 1), id, name, data, actuator, weapon);
            byId[i + 1] = definition;
            byPrototype.Add(id, definition);
        }

        return new BlockRegistry(byId, byPrototype);
    }

    /// <summary>Тип блока по Id в сетке. Для воздуха (0) и неизвестного Id возвращает null.</summary>
    public BlockDefinition? Find(ushort id) => id != 0 && id < _byId.Length ? _byId[id] : null;

    public bool TryGet(string prototypeId, out BlockDefinition definition)
    {
        definition = null!;
        return prototypeId is not null && _byPrototype.TryGetValue(prototypeId, out definition!);
    }

    /// <summary>Тип блока по идентификатору прототипа. Если такого нет, бросает понятную ошибку.</summary>
    public BlockDefinition Get(string prototypeId) =>
        TryGet(prototypeId, out var definition)
            ? definition
            : throw new KeyNotFoundException($"Прототип блока «{prototypeId}» не найден или не содержит компонент shipBlock.");
}
