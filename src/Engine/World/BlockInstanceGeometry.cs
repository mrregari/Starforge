using System.Numerics;

namespace Engine.World;

/// <summary>
/// Геометрия одного экземпляра блока в локальном пространстве корабля.
/// Центр, независимые габариты по осям и поворот хранятся отдельно от прототипа.
/// </summary>
public readonly record struct BlockInstanceGeometry
{
    private const float DefaultTolerance = 1e-5f;
    private const float RotationLengthTolerance = 1e-12f;

    public BlockInstanceGeometry(Vector3 center, BlockDimensions dimensions, Quaternion orientation)
    {
        if (!IsFinite(center))
            throw new ArgumentOutOfRangeException(nameof(center), "Центр блока должен содержать конечные координаты.");
        if (!dimensions.IsValid)
            throw new ArgumentOutOfRangeException(nameof(dimensions), "Размеры блока недопустимы.");
        if (!IsFinite(orientation) || orientation.LengthSquared() < RotationLengthTolerance)
            throw new ArgumentOutOfRangeException(nameof(orientation), "Ориентация должна быть конечным ненулевым quaternion.");

        Center = center;
        Dimensions = dimensions;
        Orientation = Quaternion.Normalize(orientation);
    }

    public Vector3 Center { get; }
    public BlockDimensions Dimensions { get; }
    public Quaternion Orientation { get; }

    public bool IsValid =>
        IsFinite(Center)
        && Dimensions.IsValid
        && IsFinite(Orientation)
        && Orientation.LengthSquared() >= RotationLengthTolerance;

    /// <summary>Преобразует точку из локальных координат блока (центр — начало координат) в локальные координаты корабля.</summary>
    public Vector3 ToStructurePoint(Vector3 blockLocalPoint)
    {
        EnsureValid();
        return Center + Vector3.Transform(blockLocalPoint, Orientation);
    }

    /// <summary>Преобразует точку из локальных координат корабля в локальные координаты блока.</summary>
    public Vector3 ToBlockPoint(Vector3 structurePoint)
    {
        EnsureValid();
        return Vector3.Transform(structurePoint - Center, Quaternion.Inverse(Orientation));
    }

    /// <summary>Проверяет попадание точки в ориентированный блок.</summary>
    public bool ContainsPoint(Vector3 structurePoint, float tolerance = DefaultTolerance)
    {
        EnsureValid();
        ValidateTolerance(tolerance);
        if (!IsFinite(structurePoint))
            return false;

        Vector3 local = ToBlockPoint(structurePoint);
        Vector3 half = Dimensions.Value * 0.5f;
        return MathF.Abs(local.X) <= half.X + tolerance
            && MathF.Abs(local.Y) <= half.Y + tolerance
            && MathF.Abs(local.Z) <= half.Z + tolerance;
    }

    /// <summary>
    /// Проверяет физический контакт двух прямоугольных блоков по площади грани.
    /// Простое касание ребром или вершиной не создаёт структурную связь.
    /// </summary>
    public bool TouchesFace(BlockInstanceGeometry other, float tolerance = 1e-4f)
    {
        EnsureValid();
        other.EnsureValid();
        ValidateTolerance(tolerance);

        Span<Vector3> axesA = stackalloc Vector3[3]
        {
            Vector3.Transform(Vector3.UnitX, Orientation),
            Vector3.Transform(Vector3.UnitY, Orientation),
            Vector3.Transform(Vector3.UnitZ, Orientation)
        };
        Span<Vector3> axesB = stackalloc Vector3[3]
        {
            Vector3.Transform(Vector3.UnitX, other.Orientation),
            Vector3.Transform(Vector3.UnitY, other.Orientation),
            Vector3.Transform(Vector3.UnitZ, other.Orientation)
        };
        Vector3 delta = other.Center - Center;

        for (int normalA = 0; normalA < 3; normalA++)
        for (int normalB = 0; normalB < 3; normalB++)
        {
            Vector3 normal = axesA[normalA];
            if (MathF.Abs(Vector3.Dot(normal, axesB[normalB])) < 0.9999f)
                continue;

            float normalDistance = MathF.Abs(Vector3.Dot(delta, normal));
            float expectedDistance = ProjectedRadius(this, normal) + ProjectedRadius(other, normal);
            if (MathF.Abs(normalDistance - expectedDistance) > tolerance)
                continue;

            bool hasFaceArea = true;
            for (int axisA = 0; axisA < 3; axisA++)
            {
                if (axisA == normalA)
                    continue;
                if (!HasPositiveProjectionOverlap(delta, axesA[axisA], this, other, tolerance))
                {
                    hasFaceArea = false;
                    break;
                }
            }

            if (!hasFaceArea)
                continue;

            for (int axisB = 0; axisB < 3; axisB++)
            {
                if (axisB == normalB)
                    continue;
                if (!HasPositiveProjectionOverlap(delta, axesB[axisB], this, other, tolerance))
                {
                    hasFaceArea = false;
                    break;
                }
            }

            if (hasFaceArea)
                return true;
        }

        return false;
    }

    private static bool HasPositiveProjectionOverlap(
        Vector3 centerDelta,
        Vector3 axis,
        BlockInstanceGeometry first,
        BlockInstanceGeometry second,
        float tolerance)
    {
        float distance = MathF.Abs(Vector3.Dot(centerDelta, axis));
        float overlap = ProjectedRadius(first, axis) + ProjectedRadius(second, axis) - distance;
        return overlap > tolerance;
    }

    private static float ProjectedRadius(BlockInstanceGeometry geometry, Vector3 axis)
    {
        Vector3 x = Vector3.Transform(Vector3.UnitX, geometry.Orientation);
        Vector3 y = Vector3.Transform(Vector3.UnitY, geometry.Orientation);
        Vector3 z = Vector3.Transform(Vector3.UnitZ, geometry.Orientation);
        Vector3 half = geometry.Dimensions.Value * 0.5f;
        return half.X * MathF.Abs(Vector3.Dot(axis, x))
             + half.Y * MathF.Abs(Vector3.Dot(axis, y))
             + half.Z * MathF.Abs(Vector3.Dot(axis, z));
    }

    /// <summary>Возвращает ограничивающий AABB ориентированного блока в координатах корабля.</summary>
    public (Vector3 Min, Vector3 Max) GetAxisAlignedBounds()
    {
        EnsureValid();
        Vector3 half = Dimensions.Value * 0.5f;
        Vector3 axisX = Vector3.Transform(Vector3.UnitX, Orientation);
        Vector3 axisY = Vector3.Transform(Vector3.UnitY, Orientation);
        Vector3 axisZ = Vector3.Transform(Vector3.UnitZ, Orientation);
        Vector3 extent = Abs(axisX) * half.X + Abs(axisY) * half.Y + Abs(axisZ) * half.Z;
        return (Center - extent, Center + extent);
    }

    /// <summary>
    /// Проверяет пересечение двух ориентированных коробок по 15 осям SAT.
    /// Простое касание граней/рёбер не считается объёмным пересечением.
    /// </summary>
    public bool Overlaps(BlockInstanceGeometry other, float tolerance = DefaultTolerance)
    {
        EnsureValid();
        other.EnsureValid();
        ValidateTolerance(tolerance);

        Span<Vector3> axesA = stackalloc Vector3[3]
        {
            Vector3.Transform(Vector3.UnitX, Orientation),
            Vector3.Transform(Vector3.UnitY, Orientation),
            Vector3.Transform(Vector3.UnitZ, Orientation)
        };
        Span<Vector3> axesB = stackalloc Vector3[3]
        {
            Vector3.Transform(Vector3.UnitX, other.Orientation),
            Vector3.Transform(Vector3.UnitY, other.Orientation),
            Vector3.Transform(Vector3.UnitZ, other.Orientation)
        };
        Span<float> halfA = stackalloc float[3]
        {
            Dimensions.X * 0.5f, Dimensions.Y * 0.5f, Dimensions.Z * 0.5f
        };
        Span<float> halfB = stackalloc float[3]
        {
            other.Dimensions.X * 0.5f, other.Dimensions.Y * 0.5f, other.Dimensions.Z * 0.5f
        };

        Vector3 centerDelta = other.Center - Center;

        // Три оси каждого блока.
        for (int i = 0; i < 3; i++)
        {
            if (IsSeparatingAxis(axesA[i], centerDelta, axesA, halfA, axesB, halfB, tolerance)
                || IsSeparatingAxis(axesB[i], centerDelta, axesA, halfA, axesB, halfB, tolerance))
                return false;
        }

        // Девять попарных векторных произведений осей. Параллельные оси пропускаются.
        for (int i = 0; i < 3; i++)
        for (int j = 0; j < 3; j++)
        {
            Vector3 cross = Vector3.Cross(axesA[i], axesB[j]);
            if (cross.LengthSquared() < 1e-12f)
                continue;

            if (IsSeparatingAxis(cross, centerDelta, axesA, halfA, axesB, halfB, tolerance))
                return false;
        }

        return true;
    }

    private static bool IsSeparatingAxis(
        Vector3 axis,
        Vector3 centerDelta,
        ReadOnlySpan<Vector3> axesA,
        ReadOnlySpan<float> halfA,
        ReadOnlySpan<Vector3> axesB,
        ReadOnlySpan<float> halfB,
        float tolerance)
    {
        float lengthSquared = axis.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared < 1e-12f)
            return false;

        axis /= MathF.Sqrt(lengthSquared);
        float radiusA = 0f;
        float radiusB = 0f;
        for (int i = 0; i < 3; i++)
        {
            radiusA += halfA[i] * MathF.Abs(Vector3.Dot(axis, axesA[i]));
            radiusB += halfB[i] * MathF.Abs(Vector3.Dot(axis, axesB[i]));
        }

        float distance = MathF.Abs(Vector3.Dot(centerDelta, axis));
        return distance >= radiusA + radiusB - tolerance;
    }

    private void EnsureValid()
    {
        if (!IsValid)
            throw new InvalidOperationException("Геометрия экземпляра блока не инициализирована или недопустима.");
    }

    private static void ValidateTolerance(float tolerance)
    {
        if (!float.IsFinite(tolerance) || tolerance < 0f)
            throw new ArgumentOutOfRangeException(nameof(tolerance));
    }

    private static Vector3 Abs(Vector3 value) =>
        new(MathF.Abs(value.X), MathF.Abs(value.Y), MathF.Abs(value.Z));

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsFinite(Quaternion value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y)
        && float.IsFinite(value.Z) && float.IsFinite(value.W);
}
