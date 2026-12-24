using System.Numerics;
using Engine.World;

namespace Engine.Structures;

/// <summary>Режим привязки нового spatial-блока к опорной поверхности.</summary>
public enum SpatialBlockSnapMode
{
    /// <summary>Точное размещение в точке попадания курсора.</summary>
    Off,
    /// <summary>Локальная сетка с началом в центре опорного блока.</summary>
    Local
}

/// <summary>Настройки сетки размещения. Визуализация сетки хранится отдельно от геометрии.</summary>
public readonly record struct SpatialBlockPlacementSettings(SpatialBlockSnapMode SnapMode, float GridSize)
{
    public const float MinimumGridSize = 0.001f;
    public const float MaximumGridSize = 1000f;

    public bool IsValid =>
        Enum.IsDefined(SnapMode)
        && float.IsFinite(GridSize)
        && GridSize >= MinimumGridSize
        && GridSize <= MaximumGridSize;
}

/// <summary>Строит геометрию нового блока, прилегающего к выбранной грани существующего блока.</summary>
public static class SpatialBlockPlacementBuilder
{
    private const float ContactEpsilon = 1e-4f;
    private const float HitPointTolerance = 1e-3f;

    /// <summary>
    /// Размещает новый блок на выбранной грани. Off использует точку попадания без округления;
    /// Local округляет касательные координаты относительно центра опорного блока.
    /// Ориентация нового блока наследуется от опорного экземпляра.
    /// </summary>
    public static bool TryCreateOnFace(
        ushort blockId,
        BlockInstanceGeometry targetGeometry,
        Vector3 hitPoint,
        Vector3 outwardNormal,
        BlockDimensions dimensions,
        SpatialBlockPlacementSettings settings,
        out SpatialBlockPlacement placement)
    {
        placement = default;
        if (blockId == 0
            || !targetGeometry.IsValid
            || !dimensions.IsValid
            || !settings.IsValid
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

        // Курсор должен указывать именно на выбранную грань опорного блока.
        if (MathF.Abs(
            GetComponent(localHit, normalAxis)
            - normalSign * GetComponent(targetHalf, normalAxis)) > HitPointTolerance * 4f)
            return false;

        // Точка прицеливания должна лежать внутри прямоугольника опорной грани.
        // Новый блок может выступать за её края, но должен иметь ненулевую площадь контакта.
        for (int axis = 0; axis < 3; axis++)
        {
            if (axis == normalAxis)
                continue;

            if (MathF.Abs(GetComponent(localHit, axis))
                > GetComponent(targetHalf, axis) + HitPointTolerance)
                return false;
        }

        // Новый блок касается опорной грани без зазора и без пересечения.
        SetComponent(
            ref localCenter,
            normalAxis,
            normalSign * (GetComponent(targetHalf, normalAxis) + GetComponent(placementHalf, normalAxis)));

        // Касательные координаты задаются выбранным режимом; размер нового блока на шаг сетки не влияет.
        for (int axis = 0; axis < 3; axis++)
        {
            if (axis == normalAxis)
                continue;

            float coordinate = GetComponent(localHit, axis);
            if (settings.SnapMode == SpatialBlockSnapMode.Local)
            {
                coordinate = SnapLocalCoordinate(
                    coordinate,
                    GetComponent(targetHalf, axis),
                    GetComponent(placementHalf, axis),
                    settings.GridSize);
            }

            SetComponent(ref localCenter, axis, coordinate);
        }

        Vector3 center = targetGeometry.Center
            + Vector3.Transform(localCenter, targetGeometry.Orientation);
        if (!IsFinite(center))
            return false;

        var geometry = new BlockInstanceGeometry(center, dimensions, targetGeometry.Orientation);
        placement = new SpatialBlockPlacement(blockId, geometry);
        return true;
    }

    private static float SnapLocalCoordinate(float coordinate, float supportHalfExtent, float placementHalfExtent, float gridSize)
    {
        // Не позволяем округлению увести блок за грань опоры так, чтобы он потерял контакт.
        float maximumCenterOffset = supportHalfExtent + placementHalfExtent - ContactEpsilon;
        if (maximumCenterOffset <= 0f)
            return 0f;

        float maximumGridIndex = MathF.Floor(maximumCenterOffset / gridSize);
        float snappedGridIndex = MathF.Round(coordinate / gridSize, MidpointRounding.AwayFromZero);
        snappedGridIndex = Math.Clamp(snappedGridIndex, -maximumGridIndex, maximumGridIndex);
        return snappedGridIndex * gridSize;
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
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
