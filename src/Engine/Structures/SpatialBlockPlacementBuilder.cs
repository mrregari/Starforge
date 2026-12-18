using System.Numerics;
using Engine.World;

namespace Engine.Structures;

/// <summary>Строит геометрию нового блока, прилегающего к выбранной грани существующего OBB.</summary>
public static class SpatialBlockPlacementBuilder
{
    /// <summary>
    /// Размещает новый блок снаружи выбранной грани. Центр берётся из точки попадания,
    /// размеры — из нового экземпляра, ориентация наследуется от целевого блока.
    /// </summary>
    public static bool TryCreateOnFace(
        ushort blockId,
        BlockInstanceGeometry targetGeometry,
        Vector3 hitPoint,
        Vector3 outwardNormal,
        BlockDimensions dimensions,
        out SpatialBlockPlacement placement)
    {
        placement = default;
        if (blockId == 0
            || !targetGeometry.IsValid
            || !dimensions.IsValid
            || !IsFinite(hitPoint)
            || !IsFinite(outwardNormal))
            return false;

        float normalLengthSquared = outwardNormal.LengthSquared();
        if (!float.IsFinite(normalLengthSquared) || normalLengthSquared < 1e-12f)
            return false;

        Vector3 normal = Vector3.Normalize(outwardNormal);
        Vector3 localNormal = Vector3.Transform(
            normal,
            Quaternion.Inverse(targetGeometry.Orientation));

        float axisX = MathF.Abs(localNormal.X);
        float axisY = MathF.Abs(localNormal.Y);
        float axisZ = MathF.Abs(localNormal.Z);
        if (MathF.Max(axisX, MathF.Max(axisY, axisZ)) < 0.999f)
            return false;

        Vector3 halfDimensions = dimensions.Value * 0.5f;
        float offset = axisX * halfDimensions.X
            + axisY * halfDimensions.Y
            + axisZ * halfDimensions.Z;
        Vector3 center = hitPoint + normal * offset;
        if (!IsFinite(center))
            return false;

        var geometry = new BlockInstanceGeometry(
            center,
            dimensions,
            targetGeometry.Orientation);
        placement = new SpatialBlockPlacement(blockId, geometry);
        return true;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X)
        && float.IsFinite(value.Y)
        && float.IsFinite(value.Z);
}
