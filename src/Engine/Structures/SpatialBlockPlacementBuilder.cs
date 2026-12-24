using System.Numerics;
using Engine.World;

namespace Engine.Structures;

/// <summary>Режим привязки нового spatial-блока к опорной поверхности.</summary>
public enum SpatialBlockSnapMode
{
    /// <summary>Точное размещение в точке попадания курсора.</summary>
    Off,
    /// <summary>Центр нового блока совмещается с центром опорного блока.</summary>
    Middle,
    /// <summary>Сетка центрирована по опорному блоку и следует его локальным осям.</summary>
    Local,
    /// <summary>Центр блока привязывается к сетке координат корабля.</summary>
    Global,
    /// <summary>Нижний угол проекции блока привязывается к сетке координат корабля.</summary>
    VoxelGrid
}

/// <summary>Настройки сетки размещения. Визуализация сетки хранится отдельно от геометрии.</summary>
public readonly record struct SpatialBlockPlacementSettings(
    SpatialBlockSnapMode SnapMode,
    float GridSize,
    Vector3 GridOrigin = default)
{
    public const float MinimumGridSize = 0.001f;
    public const float MaximumGridSize = 1000f;

    public bool IsValid =>
        Enum.IsDefined(SnapMode)
        && float.IsFinite(GridSize)
        && GridSize >= MinimumGridSize
        && GridSize <= MaximumGridSize
        && float.IsFinite(GridOrigin.X)
        && float.IsFinite(GridOrigin.Y)
        && float.IsFinite(GridOrigin.Z);
}

/// <summary>Строит геометрию нового блока, прилегающего к выбранной грани существующего блока.</summary>
public static class SpatialBlockPlacementBuilder
{
    private const float ContactEpsilon = 1e-4f;
    private const float HitPointTolerance = 1e-3f;

    /// <summary>
    /// Размещает блок на выбранной грани. Off использует точку курсора; Middle центрирует
    /// блок по опоре; Local использует оси опорного блока; Global привязывает центр к
    /// сетке корабля; VoxelGrid привязывает касательные грани блока к той же сетке.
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

        // Курсор должен указывать именно на выбранную грань опорного блока.
        if (MathF.Abs(
            GetComponent(localHit, normalAxis)
            - normalSign * GetComponent(targetHalf, normalAxis)) > HitPointTolerance * 4f)
            return false;

        // Точка прицеливания должна лежать внутри прямоугольника опорной грани.
        // Сам размещаемый блок вправе выступать за её края.
        for (int axis = 0; axis < 3; axis++)
        {
            if (axis == normalAxis)
                continue;

            if (MathF.Abs(GetComponent(localHit, axis))
                > GetComponent(targetHalf, axis) + HitPointTolerance)
                return false;
        }

        Vector3 localCenter = Vector3.Zero;
        SetComponent(
            ref localCenter,
            normalAxis,
            normalSign * (GetComponent(targetHalf, normalAxis) + GetComponent(placementHalf, normalAxis)));

        Vector3 center;
        if (settings.SnapMode is SpatialBlockSnapMode.Global or SpatialBlockSnapMode.VoxelGrid)
        {
            if (!TryCreateGlobalGridCenter(
                targetGeometry, hitPoint, normal, normalAxis, dimensions,
                settings, out center))
                return false;
        }
        else
        {
            for (int axis = 0; axis < 3; axis++)
            {
                if (axis == normalAxis)
                    continue;

                float coordinate = settings.SnapMode switch
                {
                    SpatialBlockSnapMode.Middle => 0f,
                    SpatialBlockSnapMode.Local => SnapLocalCoordinate(
                        GetComponent(localHit, axis),
                        GetComponent(targetHalf, axis),
                        GetComponent(placementHalf, axis),
                        settings.GridSize),
                    _ => GetComponent(localHit, axis)
                };
                SetComponent(ref localCenter, axis, coordinate);
            }

            center = targetGeometry.Center
                + Vector3.Transform(localCenter, targetGeometry.Orientation);
        }

        if (!IsFinite(center))
            return false;

        var geometry = new BlockInstanceGeometry(center, dimensions, targetGeometry.Orientation);
        // Важная гарантия для всех режимов: после округления блок всё ещё должен
        // иметь положительную площадь контакта с выбранной гранью опоры.
        if (!geometry.TouchesFace(targetGeometry))
            return false;

        placement = new SpatialBlockPlacement(blockId, geometry);
        return true;
    }

    private static bool TryCreateGlobalGridCenter(
        BlockInstanceGeometry target,
        Vector3 hitPoint,
        Vector3 normal,
        int normalAxis,
        BlockDimensions placementDimensions,
        SpatialBlockPlacementSettings settings,
        out Vector3 center)
    {
        center = default;
        if (!TryGetGlobalTangentBasis(normal, out Vector3 tangentU, out Vector3 tangentV))
            return false;

        Vector3 relativeHit = hitPoint - settings.GridOrigin;
        Vector3 relativeTarget = target.Center - settings.GridOrigin;
        Vector3 halfTarget = target.Dimensions.Value * 0.5f;
        Vector3 halfPlacement = placementDimensions.Value * 0.5f;

        float targetExtentU = ProjectedHalfExtent(halfTarget, target.Orientation, tangentU);
        float targetExtentV = ProjectedHalfExtent(halfTarget, target.Orientation, tangentV);
        float placementExtentU = ProjectedHalfExtent(halfPlacement, target.Orientation, tangentU);
        float placementExtentV = ProjectedHalfExtent(halfPlacement, target.Orientation, tangentV);
        float targetExtentNormal = ProjectedHalfExtent(halfTarget, target.Orientation, normal);
        float placementExtentNormal = ProjectedHalfExtent(halfPlacement, target.Orientation, normal);

        float targetU = Vector3.Dot(relativeTarget, tangentU);
        float targetV = Vector3.Dot(relativeTarget, tangentV);
        float hitU = Vector3.Dot(relativeHit, tangentU);
        float hitV = Vector3.Dot(relativeHit, tangentV);
        float phaseU = 0f;
        float phaseV = 0f;
        if (settings.SnapMode == SpatialBlockSnapMode.VoxelGrid)
        {
            // Привязывается реальная вершина размещаемого блока на контактной грани,
            // а не нижняя точка его проекционного AABB.
            int tangentAxisA = (normalAxis + 1) % 3;
            int tangentAxisB = (normalAxis + 2) % 3;
            Vector3 localCornerOffset = Vector3.Zero;
            SetComponent(ref localCornerOffset, normalAxis,
                -MathF.Sign(GetComponent(
                    Vector3.Transform(normal, Quaternion.Inverse(target.Orientation)), normalAxis))
                * GetComponent(halfPlacement, normalAxis));
            SetComponent(ref localCornerOffset, tangentAxisA, -GetComponent(halfPlacement, tangentAxisA));
            SetComponent(ref localCornerOffset, tangentAxisB, -GetComponent(halfPlacement, tangentAxisB));
            Vector3 structureCornerOffset = Vector3.Transform(localCornerOffset, target.Orientation);
            phaseU = -Vector3.Dot(structureCornerOffset, tangentU);
            phaseV = -Vector3.Dot(structureCornerOffset, tangentV);
        }

        if (!TrySnapWithinContact(
                hitU, settings.GridSize, phaseU,
                targetU - targetExtentU - placementExtentU + ContactEpsilon,
                targetU + targetExtentU + placementExtentU - ContactEpsilon,
                out float centerU)
            || !TrySnapWithinContact(
                hitV, settings.GridSize, phaseV,
                targetV - targetExtentV - placementExtentV + ContactEpsilon,
                targetV + targetExtentV + placementExtentV - ContactEpsilon,
                out float centerV))
            return false;

        float supportFaceNormal = Vector3.Dot(relativeTarget, normal) + targetExtentNormal;
        float centerNormal = supportFaceNormal + placementExtentNormal;
        center = settings.GridOrigin
            + tangentU * centerU
            + tangentV * centerV
            + normal * centerNormal;
        return IsFinite(center);
    }

    private static bool TrySnapWithinContact(
        float coordinate,
        float gridSize,
        float phase,
        float minimum,
        float maximum,
        out float snapped)
    {
        snapped = default;
        if (!float.IsFinite(coordinate)
            || !float.IsFinite(minimum)
            || !float.IsFinite(maximum)
            || minimum > maximum)
            return false;

        float minimumIndex = MathF.Ceiling((minimum - phase) / gridSize);
        float maximumIndex = MathF.Floor((maximum - phase) / gridSize);
        if (minimumIndex > maximumIndex)
            return false;

        float index = MathF.Round(
            (coordinate - phase) / gridSize,
            MidpointRounding.AwayFromZero);
        index = Math.Clamp(index, minimumIndex, maximumIndex);
        snapped = index * gridSize + phase;
        return float.IsFinite(snapped);
    }

    private static bool TryGetGlobalTangentBasis(
        Vector3 normal,
        out Vector3 tangentU,
        out Vector3 tangentV)
    {
        tangentU = default;
        tangentV = default;
        Vector3 normalized = Vector3.Normalize(normal);
        Vector3 reference = Vector3.UnitX;
        float smallestAlignment = MathF.Abs(Vector3.Dot(reference, normalized));
        float alignmentY = MathF.Abs(Vector3.Dot(Vector3.UnitY, normalized));
        if (alignmentY < smallestAlignment)
        {
            reference = Vector3.UnitY;
            smallestAlignment = alignmentY;
        }
        float alignmentZ = MathF.Abs(Vector3.Dot(Vector3.UnitZ, normalized));
        if (alignmentZ < smallestAlignment)
            reference = Vector3.UnitZ;

        Vector3 projected = reference - normalized * Vector3.Dot(reference, normalized);
        if (projected.LengthSquared() < 1e-10f)
            return false;

        tangentU = Vector3.Normalize(projected);
        tangentV = Vector3.Normalize(Vector3.Cross(normalized, tangentU));
        return IsFinite(tangentU) && IsFinite(tangentV);
    }

    private static float ProjectedHalfExtent(
        Vector3 halfDimensions,
        Quaternion orientation,
        Vector3 axis)
    {
        Vector3 blockX = Vector3.Transform(Vector3.UnitX, orientation);
        Vector3 blockY = Vector3.Transform(Vector3.UnitY, orientation);
        Vector3 blockZ = Vector3.Transform(Vector3.UnitZ, orientation);
        return halfDimensions.X * MathF.Abs(Vector3.Dot(axis, blockX))
            + halfDimensions.Y * MathF.Abs(Vector3.Dot(axis, blockY))
            + halfDimensions.Z * MathF.Abs(Vector3.Dot(axis, blockZ));
    }

    private static float SnapLocalCoordinate(
        float coordinate,
        float supportHalfExtent,
        float placementHalfExtent,
        float gridSize)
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
