using System.Numerics;
using Engine.World;

namespace Engine.Structures;

/// <summary>
/// Строит зеркальную копию spatial-блока относительно плоскости, перпендикулярной
/// локальной оси конструкции. Для сохранения правой системы координат отражение
/// формы компенсируется отдельным convex-вариантом, а ориентация остаётся quaternion.
/// </summary>
public static class SpatialBlockMirrorBuilder
{
    private const float DefaultGeometryTolerance = 1e-4f;
    private const float MinimumRotationLengthSquared = 1e-12f;

    /// <summary>Возвращает convex-форму после отражения её локальных координат по X.</summary>
    public static BlockShapeKind GetMirroredShape(BlockShapeKind shape) => shape switch
    {
        BlockShapeKind.Box => BlockShapeKind.Box,
        BlockShapeKind.Wedge => BlockShapeKind.MirroredWedge,
        BlockShapeKind.CornerWedge => BlockShapeKind.MirroredCornerWedge,
        BlockShapeKind.BeveledBox => BlockShapeKind.BeveledBox,
        BlockShapeKind.MirroredWedge => BlockShapeKind.Wedge,
        BlockShapeKind.MirroredCornerWedge => BlockShapeKind.CornerWedge,
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "Неизвестная форма блока.")
    };

    /// <summary>
    /// Создаёт отражённое размещение относительно X/Y/Z-плоскости с указанной координатой.
    /// Координата и ось заданы в локальном пространстве корабля.
    /// </summary>
    public static bool TryCreateMirror(
        SpatialBlockPlacement source,
        BlockShapeKind sourceShape,
        BlockRotationAxis axis,
        float planeCoordinate,
        out SpatialBlockPlacement mirrored)
    {
        mirrored = default;
        if (source.BlockId == 0
            || !source.Geometry.IsValid
            || !Enum.IsDefined(sourceShape)
            || (source.ShapeOverride is { } sourceOverride
                && (!Enum.IsDefined(sourceOverride) || sourceOverride != sourceShape))
            || !Enum.IsDefined(axis)
            || !float.IsFinite(planeCoordinate))
            return false;

        Vector3 center = source.Geometry.Center;
        switch (axis)
        {
            case BlockRotationAxis.X:
                center.X = 2f * planeCoordinate - center.X;
                break;
            case BlockRotationAxis.Y:
                center.Y = 2f * planeCoordinate - center.Y;
                break;
            case BlockRotationAxis.Z:
                center.Z = 2f * planeCoordinate - center.Z;
                break;
            default:
                return false;
        }

        if (!IsFinite(center))
            return false;

        Matrix4x4 structureReflection = axis switch
        {
            BlockRotationAxis.X => Matrix4x4.CreateScale(-1f, 1f, 1f),
            BlockRotationAxis.Y => Matrix4x4.CreateScale(1f, -1f, 1f),
            BlockRotationAxis.Z => Matrix4x4.CreateScale(1f, 1f, -1f),
            _ => default
        };

        // System.Numerics composes row-vector transforms left-to-right:
        // p' = p * localReflection * sourceRotation * structureReflection.
        // The two reflections cancel their negative determinant, leaving a valid rotation.
        Matrix4x4 mirroredRotation =
            Matrix4x4.CreateScale(-1f, 1f, 1f)
            * Matrix4x4.CreateFromQuaternion(source.Geometry.Orientation)
            * structureReflection;
        Quaternion orientation = Quaternion.CreateFromRotationMatrix(mirroredRotation);
        float rotationLengthSquared = orientation.LengthSquared();
        if (!IsFinite(orientation)
            || !float.IsFinite(rotationLengthSquared)
            || rotationLengthSquared < MinimumRotationLengthSquared)
            return false;

        orientation = Quaternion.Normalize(orientation);
        BlockShapeKind mirroredShape = GetMirroredShape(sourceShape);
        BlockShapeKind? shapeOverride = mirroredShape == sourceShape
            ? source.ShapeOverride
            : mirroredShape;

        try
        {
            var geometry = new BlockInstanceGeometry(center, source.Geometry.Dimensions, orientation);
            mirrored = new SpatialBlockPlacement(source.BlockId, geometry, shapeOverride);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    /// <summary>
    /// Проверяет, что две convex-геометрии занимают один и тот же объём. Это позволяет
    /// не создавать дубликат, когда симметричный блок расположен точно в плоскости зеркала.
    /// </summary>
    public static bool HasSameOccupiedGeometry(
        SpatialBlockPlacement first,
        BlockShapeKind firstShape,
        SpatialBlockPlacement second,
        BlockShapeKind secondShape,
        float tolerance = DefaultGeometryTolerance)
    {
        if (!first.Geometry.IsValid
            || !second.Geometry.IsValid
            || first.BlockId != second.BlockId
            || !Enum.IsDefined(firstShape)
            || !Enum.IsDefined(secondShape)
            || !float.IsFinite(tolerance)
            || tolerance < 0f)
            return false;

        ConvexBlockShape firstConvex = ConvexBlockShapeLibrary.Get(firstShape);
        ConvexBlockShape secondConvex = ConvexBlockShapeLibrary.Get(secondShape);
        if (firstConvex.Vertices.Count != secondConvex.Vertices.Count)
            return false;

        Vector3 firstSize = first.Geometry.Dimensions.Value;
        Vector3 secondSize = second.Geometry.Dimensions.Value;
        float toleranceSquared = tolerance * tolerance;
        var matched = new bool[secondConvex.Vertices.Count];

        foreach (Vector3 vertex in firstConvex.Vertices)
        {
            Vector3 firstPoint = first.Geometry.ToStructurePoint(vertex * firstSize);
            bool found = false;
            for (int i = 0; i < secondConvex.Vertices.Count; i++)
            {
                if (matched[i])
                    continue;

                Vector3 secondPoint = second.Geometry.ToStructurePoint(secondConvex.Vertices[i] * secondSize);
                if (Vector3.DistanceSquared(firstPoint, secondPoint) > toleranceSquared)
                    continue;

                matched[i] = true;
                found = true;
                break;
            }

            if (!found)
                return false;
        }

        return true;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsFinite(Quaternion value) =>
        float.IsFinite(value.X)
        && float.IsFinite(value.Y)
        && float.IsFinite(value.Z)
        && float.IsFinite(value.W);
}
