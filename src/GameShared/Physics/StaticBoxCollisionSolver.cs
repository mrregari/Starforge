using System.Numerics;

namespace GameShared.Physics;

/// <summary>
/// SAT narrowphase для двух ориентированных коробок.
/// Sweep использует непрерывный SAT при линейном перемещении и неизменной ориентации за один шаг.
/// </summary>
public static class StaticBoxCollisionSolver
{
    private const float AxisEpsilonSquared = 1e-10f;
    private const float SeparationTolerance = 1e-5f;

    /// <summary>
    /// Проверяет объёмное пересечение. Normal направлена от second к first,
    /// а penetration задаёт минимальное смещение first для выхода из пересечения.
    /// Простое касание не считается проникновением.
    /// </summary>
    public static bool TryGetOverlap(
        in OrientedBox3 first,
        in OrientedBox3 second,
        out Vector3 normal,
        out float penetration)
    {
        normal = Vector3.Zero;
        penetration = 0f;
        if (!first.IsValid || !second.IsValid)
            return false;

        Span<Vector3> axes = stackalloc Vector3[15];
        int axisCount = BuildAxes(first, second, axes);
        Vector3 centerDelta = first.Center - second.Center;
        float minimumOverlap = float.PositiveInfinity;
        Vector3 minimumAxis = Vector3.Zero;

        for (int i = 0; i < axisCount; i++)
        {
            Vector3 axis = axes[i];
            float distance = Vector3.Dot(centerDelta, axis);
            float overlap = first.ProjectedRadius(axis)
                + second.ProjectedRadius(axis)
                - MathF.Abs(distance);

            if (!float.IsFinite(overlap) || overlap <= SeparationTolerance)
                return false;

            if (overlap < minimumOverlap)
            {
                minimumOverlap = overlap;
                minimumAxis = distance >= 0f ? axis : -axis;
            }
        }

        if (!float.IsFinite(minimumOverlap) || minimumAxis == Vector3.Zero)
            return false;

        normal = minimumAxis;
        penetration = minimumOverlap;
        return true;
    }

    /// <summary>
    /// Swept SAT между moving и obstacle за отрезок displacement.
    /// Не допускает пролёт сквозь тонкие панели при больших скоростях.
    /// Поворот коллайдера в пределах этого короткого шага считается постоянным.
    /// </summary>
    public static bool TrySweep(
        in OrientedBox3 moving,
        Vector3 displacement,
        in OrientedBox3 obstacle,
        out float timeOfImpact,
        out Vector3 normal)
    {
        timeOfImpact = 0f;
        normal = Vector3.Zero;
        if (!moving.IsValid || !obstacle.IsValid || !IsFinite(displacement))
            return false;

        if (TryGetOverlap(moving, obstacle, out normal, out _))
            return true;

        if (displacement.LengthSquared() <= AxisEpsilonSquared)
            return false;

        Span<Vector3> axes = stackalloc Vector3[15];
        int axisCount = BuildAxes(moving, obstacle, axes);
        Vector3 centerDelta = moving.Center - obstacle.Center;

        float globalEntry = float.NegativeInfinity;
        float globalExit = float.PositiveInfinity;
        Vector3 entryNormal = Vector3.Zero;

        for (int i = 0; i < axisCount; i++)
        {
            Vector3 axis = axes[i];
            float distance = Vector3.Dot(centerDelta, axis);
            float radius = moving.ProjectedRadius(axis) + obstacle.ProjectedRadius(axis);
            float velocity = Vector3.Dot(displacement, axis);

            if (MathF.Abs(velocity) <= 1e-8f)
            {
                if (MathF.Abs(distance) > radius + SeparationTolerance)
                    return false;
                continue;
            }

            float firstTime = (-radius - distance) / velocity;
            float secondTime = (radius - distance) / velocity;
            float axisEntry = MathF.Min(firstTime, secondTime);
            float axisExit = MathF.Max(firstTime, secondTime);

            if (axisEntry > globalEntry)
            {
                globalEntry = axisEntry;
                float impactDistance = distance + velocity * axisEntry;
                entryNormal = impactDistance >= 0f ? axis : -axis;
            }

            globalExit = MathF.Min(globalExit, axisExit);
            if (globalEntry > globalExit + SeparationTolerance)
                return false;
        }

        // Отдельно исключаем уже прошедшее столкновение и контакт при движении от препятствия.
        if (!float.IsFinite(globalEntry)
            || globalEntry < -SeparationTolerance
            || globalEntry > 1f
            || globalExit < 0f
            || entryNormal == Vector3.Zero)
        {
            return false;
        }

        timeOfImpact = Math.Clamp(globalEntry, 0f, 1f);
        normal = entryNormal;
        return true;
    }

    private static int BuildAxes(
        in OrientedBox3 first,
        in OrientedBox3 second,
        Span<Vector3> axes)
    {
        Span<Vector3> firstAxes = stackalloc Vector3[3]
        {
            first.AxisX, first.AxisY, first.AxisZ
        };
        Span<Vector3> secondAxes = stackalloc Vector3[3]
        {
            second.AxisX, second.AxisY, second.AxisZ
        };

        int count = 0;
        for (int i = 0; i < 3; i++)
            axes[count++] = firstAxes[i];
        for (int i = 0; i < 3; i++)
            axes[count++] = secondAxes[i];

        for (int i = 0; i < 3; i++)
        for (int j = 0; j < 3; j++)
        {
            Vector3 cross = Vector3.Cross(firstAxes[i], secondAxes[j]);
            float lengthSquared = cross.LengthSquared();
            if (!float.IsFinite(lengthSquared) || lengthSquared <= AxisEpsilonSquared)
                continue;

            axes[count++] = cross / MathF.Sqrt(lengthSquared);
        }

        return count;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
