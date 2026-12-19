using System.Numerics;
using Engine.World;

namespace Engine.Structures;

/// <summary>Строит геометрию нового блока, прилегающего к выбранной грани существующего блока.</summary>
public static class SpatialBlockPlacementBuilder
{
    /// <summary>
    /// Размещает новый блок без construction-grid: опорная грань остаётся общей,
    /// а центр на плоскости грани привязывается к ближайшему месту с шагом размера нового блока.
    /// Ориентация нового блока наследуется от опорного экземпляра.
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
        Quaternion inverseOrientation = Quaternion.Inverse(targetGeometry.Orientation);
        Vector3 localNormal = Vector3.Normalize(Vector3.Transform(normal, inverseOrientation));
        Vector3 localHit = Vector3.Transform(hitPoint - targetGeometry.Center, inverseOrientation);

        float axisX = MathF.Abs(localNormal.X);
        float axisY = MathF.Abs(localNormal.Y);
        float axisZ = MathF.Abs(localNormal.Z);
        if (MathF.Max(axisX, MathF.Max(axisY, axisZ)) < 0.999f)
            return false;

        int normalAxis = axisX >= axisY && axisX >= axisZ ? 0
            : axisY >= axisZ ? 1
            : 2;
        float normalSign = MathF.Sign(GetComponent(localNormal, normalAxis));
        if (normalSign == 0f)
            return false;

        Vector3 targetHalf = targetGeometry.Dimensions.Value * 0.5f;
        Vector3 placementHalf = dimensions.Value * 0.5f;
        Vector3 localCenter = Vector3.Zero;

        // Новый блок касается опорной грани без зазора и без пересечения.
        SetComponent(
            ref localCenter,
            normalAxis,
            normalSign * (GetComponent(targetHalf, normalAxis) + GetComponent(placementHalf, normalAxis)));

        // На плоскости опоры размещаем блоки рядами, размер к размеру.
        // Это убирает произвольный сдвиг мышью и даёт повторяемые габариты/стыки без мировой сетки.
        for (int axis = 0; axis < 3; axis++)
        {
            if (axis == normalAxis)
                continue;

            float targetExtent = GetComponent(targetHalf, axis);
            float step = GetComponent(dimensions.Value, axis);
            float span = targetExtent * 2f;
            int slotCount = (int)MathF.Floor(span / step + 1e-5f);
            float snappedCenter = 0f;

            if (slotCount > 0)
            {
                // Если размер не делит грань целиком, остаток распределяется по краям.
                // Слоты остаются одинаковыми и никогда не начинают пересекаться из-за Clamp.
                float occupiedSpan = slotCount * step;
                float firstCenter = -occupiedSpan * 0.5f + step * 0.5f;
                float slot = MathF.Round(
                    (GetComponent(localHit, axis) - firstCenter) / step,
                    MidpointRounding.AwayFromZero);
                slot = Math.Clamp(slot, 0f, slotCount - 1f);
                snappedCenter = firstCenter + slot * step;
            }

            SetComponent(ref localCenter, axis, snappedCenter);
        }

        Vector3 center = targetGeometry.Center
            + Vector3.Transform(localCenter, targetGeometry.Orientation);
        if (!IsFinite(center))
            return false;

        var geometry = new BlockInstanceGeometry(center, dimensions, targetGeometry.Orientation);
        placement = new SpatialBlockPlacement(blockId, geometry);
        return true;
    }

    private static float GetComponent(Vector3 value, int axis) => axis switch
    {
        0 => value.X,
        1 => value.Y,
        _ => value.Z
    };

    private static void SetComponent(ref Vector3 value, int axis, float component)
    {
        switch (axis)
        {
            case 0: value.X = component; break;
            case 1: value.Y = component; break;
            default: value.Z = component; break;
        }
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X)
        && float.IsFinite(value.Y)
        && float.IsFinite(value.Z);
}
