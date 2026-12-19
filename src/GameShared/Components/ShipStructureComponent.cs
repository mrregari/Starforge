using Engine.Entities;
using Engine.Structures;

namespace GameShared.Components;

/// <summary>Авторитетная блочная конструкция корабля, принадлежащая ECS-сущности.</summary>
public sealed class ShipStructureComponent(BlockStructure structure) : IComponent
{
    private long _cachedGeometryRevision = long.MinValue;
    private ShipPropulsionStats _cachedPropulsionStats;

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

        foreach (var block in Structure.EnumerateSpatialBlocks())
        {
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
        }

        _cachedPropulsionStats = new ShipPropulsionStats(
            ToFiniteFloat(maxThrust),
            ToFiniteFloat(maneuveringTorque),
            ToFiniteFloat(powerOutput),
            ToFiniteFloat(powerDraw));
        _cachedGeometryRevision = revision;
        return _cachedPropulsionStats;
    }

    private static float ToFiniteFloat(double value) =>
        (float)Math.Clamp(value, 0d, float.MaxValue);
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
