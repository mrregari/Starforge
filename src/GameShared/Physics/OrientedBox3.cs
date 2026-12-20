using System.Numerics;

namespace GameShared.Physics;

/// <summary>
/// Прямоугольный коллайдер в мировом пространстве.
/// HalfExtents — половины размеров вдоль локальных осей Orientation.
/// </summary>
public readonly record struct OrientedBox3
{
    public OrientedBox3(Vector3 center, Vector3 halfExtents, Quaternion orientation)
    {
        if (!IsFinite(center))
            throw new ArgumentOutOfRangeException(nameof(center));
        if (!IsFinite(halfExtents)
            || halfExtents.X <= 0f || halfExtents.Y <= 0f || halfExtents.Z <= 0f)
            throw new ArgumentOutOfRangeException(nameof(halfExtents));
        if (!IsFinite(orientation) || orientation.LengthSquared() <= 1e-12f)
            throw new ArgumentOutOfRangeException(nameof(orientation));

        Center = center;
        HalfExtents = halfExtents;
        Orientation = Quaternion.Normalize(orientation);
    }

    public Vector3 Center { get; }
    public Vector3 HalfExtents { get; }
    public Quaternion Orientation { get; }

    public bool IsValid =>
        IsFinite(Center)
        && IsFinite(HalfExtents)
        && HalfExtents.X > 0f && HalfExtents.Y > 0f && HalfExtents.Z > 0f
        && IsFinite(Orientation)
        && Orientation.LengthSquared() > 1e-12f;

    public Vector3 AxisX => Vector3.Transform(Vector3.UnitX, Orientation);
    public Vector3 AxisY => Vector3.Transform(Vector3.UnitY, Orientation);
    public Vector3 AxisZ => Vector3.Transform(Vector3.UnitZ, Orientation);

    public Vector3 SupportPoint(Vector3 direction)
    {
        if (!IsValid || !IsFinite(direction) || direction.LengthSquared() <= 1e-12f)
            throw new ArgumentOutOfRangeException(nameof(direction));

        Vector3 x = AxisX;
        Vector3 y = AxisY;
        Vector3 z = AxisZ;

        return Center
            + x * (Vector3.Dot(x, direction) >= 0f ? HalfExtents.X : -HalfExtents.X)
            + y * (Vector3.Dot(y, direction) >= 0f ? HalfExtents.Y : -HalfExtents.Y)
            + z * (Vector3.Dot(z, direction) >= 0f ? HalfExtents.Z : -HalfExtents.Z);
    }

    public float ProjectedRadius(Vector3 axis)
    {
        if (!IsValid || !IsFinite(axis) || axis.LengthSquared() <= 1e-12f)
            throw new ArgumentOutOfRangeException(nameof(axis));

        return HalfExtents.X * MathF.Abs(Vector3.Dot(AxisX, axis))
            + HalfExtents.Y * MathF.Abs(Vector3.Dot(AxisY, axis))
            + HalfExtents.Z * MathF.Abs(Vector3.Dot(AxisZ, axis));
    }

    public OrientedBox3 Translated(Vector3 offset) =>
        new(Center + offset, HalfExtents, Orientation);

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsFinite(Quaternion value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y)
        && float.IsFinite(value.Z) && float.IsFinite(value.W);
}
