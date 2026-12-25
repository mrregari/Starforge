using System.Numerics;
using Engine.Entities;
using Engine.Structures;
using Engine.World;

namespace GameShared.Components;

/// <summary>Одна выпуклая форма в локальных координатах динамического тела.</summary>
public readonly record struct DynamicColliderShape(
    ConvexBlockShape Shape,
    BlockInstanceGeometry Geometry);

/// <summary>
/// Составная collision geometry динамического тела, которое не обязано быть кораблём.
/// Масса, центр масс и инерция задаются относительно локального начала сущности.
/// </summary>
[Engine.Entities.ComponentStatePolicyAttribute(Engine.Entities.ComponentStatePolicy.PrototypeData | Engine.Entities.ComponentStatePolicy.RuntimeState)]
public sealed class DynamicColliderComponent : IComponent
{
    private readonly DynamicColliderShape[] _colliders;

    public DynamicColliderComponent(
        float mass,
        Vector3 centerOfMass,
        StructureInertiaTensor inertia,
        IEnumerable<DynamicColliderShape> colliders)
    {
        if (!float.IsFinite(mass) || mass <= 1e-3f)
            throw new ArgumentOutOfRangeException(nameof(mass));
        if (!IsFinite(centerOfMass))
            throw new ArgumentOutOfRangeException(nameof(centerOfMass));

        ArgumentNullException.ThrowIfNull(colliders);
        _colliders = colliders.ToArray();
        if (_colliders.Length == 0)
            throw new ArgumentException("Динамическому телу нужна хотя бы одна выпуклая форма.", nameof(colliders));

        foreach (DynamicColliderShape collider in _colliders)
        {
            if (collider.Shape is null || !collider.Geometry.IsValid)
                throw new ArgumentException("Коллайдер содержит некорректную выпуклую форму или геометрию.", nameof(colliders));
        }

        if (!inertia.TrySolve(Vector3.UnitX, out _)
            || !inertia.TrySolve(Vector3.UnitY, out _)
            || !inertia.TrySolve(Vector3.UnitZ, out _))
        {
            throw new ArgumentOutOfRangeException(nameof(inertia), "Тензор инерции должен быть конечным и положительно определённым.");
        }

        Mass = mass;
        CenterOfMass = centerOfMass;
        Inertia = inertia;
        Colliders = Array.AsReadOnly(_colliders);
    }

    public float Mass { get; }
    public Vector3 CenterOfMass { get; }
    public StructureInertiaTensor Inertia { get; }
    public IReadOnlyList<DynamicColliderShape> Colliders { get; }

    /// <summary>
    /// Создаёт одиночный выпуклый коллайдер по массе, форме и размерам.
    /// Начало сущности совмещается с центром масс, в том числе для несимметричных форм.
    /// </summary>
    public static DynamicColliderComponent CreateSingleShape(
        float mass,
        BlockShapeKind shapeKind,
        BlockDimensions dimensions)
    {
        if (!float.IsFinite(mass) || mass <= 1e-3f)
            throw new ArgumentOutOfRangeException(nameof(mass));
        if (!dimensions.IsValid)
            throw new ArgumentOutOfRangeException(nameof(dimensions));

        ConvexBlockShape shape = ConvexBlockShapeLibrary.Get(shapeKind);
        ConvexShapeMassProperties unitDensity =
            shape.CalculateMassProperties(dimensions, density: 1d);
        if (!double.IsFinite(unitDensity.Volume) || unitDensity.Volume <= 1e-12d)
            throw new InvalidOperationException("Выпуклая форма не имеет допустимого объёма.");

        double density = mass / unitDensity.Volume;
        ConvexShapeMassProperties properties =
            shape.CalculateMassProperties(dimensions, density);

        var inertia = new StructureInertiaTensor(
            properties.Ixx,
            properties.Iyy,
            properties.Izz,
            properties.Ixy,
            properties.Ixz,
            properties.Iyz);
        var geometry = new BlockInstanceGeometry(
            -properties.CenterOffset,
            dimensions,
            Quaternion.Identity);

        return new DynamicColliderComponent(
            mass,
            Vector3.Zero,
            inertia,
            [new DynamicColliderShape(shape, geometry)]);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
