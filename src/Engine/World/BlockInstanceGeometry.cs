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
        Span<float> rotation = stackalloc float[9];
        Span<float> absRotation = stackalloc float[9];
        Span<float> translation = stackalloc float[3];

        Vector3 centerDelta = other.Center - Center;
        for (int i = 0; i < 3; i++)
        {
            translation[i] = Vector3.Dot(centerDelta, axesA[i]);
            for (int j = 0; j < 3; j++)
            {
                float dot = Vector3.Dot(axesA[i], axesB[j]);
                rotation[i * 3 + j] = dot;
                absRotation[i * 3 + j] = MathF.Abs(dot) + 1e-6f;
            }
        }

        // Три оси первого блока.
        for (int i = 0; i < 3; i++)
        {
            float radiusB = 0f;
            for (int j = 0; j < 3; j++)
                radiusB += halfB[j] * absRotation[i * 3 + j];
            if (MathF.Abs(translation[i]) >= halfA[i] + radiusB - tolerance)
                return false;
        }

        // Три оси второго блока.
        for (int j = 0; j < 3; j++)
        {
            float radiusA = 0f;
            float distance = MathF.Abs(Vector3.Dot(centerDelta, axesB[j]));
            for (int i = 0; i < 3; i++)
                radiusA += halfA[i] * absRotation[i * 3 + j];
            if (distance >= radiusA + halfB[j] - tolerance)
                return false;
        }

        // Девять попарных векторных произведений осей.
        for (int i = 0; i < 3; i++)
        for (int j = 0; j < 3; j++)
        {
            int i1 = (i + 1) % 3;
            int i2 = (i + 2) % 3;
            int j1 = (j + 1) % 3;
            int j2 = (j + 2) % 3;

            float radiusA = halfA[i1] * absRotation[i2 * 3 + j]
                + halfA[i2] * absRotation[i1 * 3 + j];
            float radiusB = halfB[j1] * absRotation[i * 3 + j2]
                + halfB[j2] * absRotation[i * 3 + j1];
            float distance = MathF.Abs(
                translation[i2] * rotation[i1 * 3 + j]
                - translation[i1] * rotation[i2 * 3 + j]);

            if (distance >= radiusA + radiusB - tolerance)
                return false;
        }

        return true;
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
