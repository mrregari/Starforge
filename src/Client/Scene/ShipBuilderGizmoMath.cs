using System.Numerics;

namespace Starforge.Client;

/// <summary>Численная геометрия для drag-gizmo строительства.</summary>
public static class ShipBuilderGizmoMath
{
    /// <summary>Округляет смещение к ближайшему шагу, симметрично для положительного и отрицательного направления.</summary>
    public static float SnapOffset(float offset, float step)
    {
        if (!float.IsFinite(offset))
            throw new ArgumentOutOfRangeException(nameof(offset));
        if (!float.IsFinite(step) || step <= 0f)
            throw new ArgumentOutOfRangeException(nameof(step));

        return MathF.Round(offset / step, MidpointRounding.AwayFromZero) * step;
    }

    /// <summary>Округляет угол к ближайшему шагу в радианах, симметрично для обоих направлений.</summary>
    public static float SnapAngleRadians(float angleRadians, float stepRadians)
    {
        if (!float.IsFinite(angleRadians))
            throw new ArgumentOutOfRangeException(nameof(angleRadians));
        if (!float.IsFinite(stepRadians) || stepRadians <= 0f)
            throw new ArgumentOutOfRangeException(nameof(stepRadians));

        return MathF.Round(angleRadians / stepRadians, MidpointRounding.AwayFromZero) * stepRadians;
    }

    /// <summary>Вычисляет кратчайший знаковый угол между двумя направлениями вокруг заданной оси.</summary>
    public static bool TryGetSignedAngle(
        Vector3 startVector,
        Vector3 currentVector,
        Vector3 axis,
        out float angleRadians)
    {
        angleRadians = 0f;
        if (!IsFinite(startVector) || !IsFinite(currentVector) || !IsFinite(axis)
            || startVector.LengthSquared() < 1e-10f
            || currentVector.LengthSquared() < 1e-10f
            || axis.LengthSquared() < 1e-10f)
            return false;

        Vector3 normal = Vector3.Normalize(axis);
        Vector3 start = startVector - normal * Vector3.Dot(startVector, normal);
        Vector3 current = currentVector - normal * Vector3.Dot(currentVector, normal);
        if (start.LengthSquared() < 1e-10f || current.LengthSquared() < 1e-10f)
            return false;

        start = Vector3.Normalize(start);
        current = Vector3.Normalize(current);
        float sine = Vector3.Dot(normal, Vector3.Cross(start, current));
        float cosine = Math.Clamp(Vector3.Dot(start, current), -1f, 1f);
        angleRadians = MathF.Atan2(sine, cosine);
        return float.IsFinite(angleRadians);
    }

    /// <summary>Привязывает произвольный угол к четвертям оборота и возвращает эквивалентное число шагов -2..2.</summary>
    public static int SnapQuarterTurns(float angleRadians)
    {
        if (!float.IsFinite(angleRadians))
            throw new ArgumentOutOfRangeException(nameof(angleRadians));

        float wrapped = MathF.IEEERemainder(angleRadians, MathF.Tau);
        int turns = (int)MathF.Round(
            wrapped / (MathF.PI * 0.5f),
            MidpointRounding.AwayFromZero);

        if (turns > 2)
            turns -= 4;
        else if (turns < -2)
            turns += 4;

        return turns;
    }

    /// <summary>Пересекает луч с плоскостью и возвращает точку и положительное расстояние вдоль луча.</summary>
    public static bool TryIntersectRayPlane(
        Vector3 rayOrigin,
        Vector3 rayDirection,
        Vector3 planePoint,
        Vector3 planeNormal,
        out Vector3 intersection,
        out float rayDistance)
    {
        intersection = default;
        rayDistance = 0f;

        if (!IsFinite(rayOrigin) || !IsFinite(rayDirection)
            || !IsFinite(planePoint) || !IsFinite(planeNormal)
            || rayDirection.LengthSquared() < 1e-10f
            || planeNormal.LengthSquared() < 1e-10f)
            return false;

        Vector3 direction = Vector3.Normalize(rayDirection);
        Vector3 normal = Vector3.Normalize(planeNormal);
        float denominator = Vector3.Dot(direction, normal);
        if (MathF.Abs(denominator) < 1e-5f)
            return false;

        float distance = Vector3.Dot(planePoint - rayOrigin, normal) / denominator;
        if (!float.IsFinite(distance) || distance < 0f)
            return false;

        intersection = rayOrigin + direction * distance;
        rayDistance = distance;
        return IsFinite(intersection);
    }

    /// <summary>Проверяет, проходит ли луч в пределах радиуса от конечного осевого сегмента.</summary>
    public static bool TryRaycastAxisSegment(
        Vector3 rayOrigin,
        Vector3 rayDirection,
        Vector3 segmentStart,
        Vector3 segmentAxis,
        float segmentLength,
        float hitRadius,
        out float rayDistance)
    {
        rayDistance = 0f;
        if (!IsFinite(rayOrigin) || !IsFinite(rayDirection) || !IsFinite(segmentStart)
            || !IsFinite(segmentAxis) || !float.IsFinite(segmentLength) || segmentLength <= 0f
            || !float.IsFinite(hitRadius) || hitRadius <= 0f
            || rayDirection.LengthSquared() < 1e-10f
            || segmentAxis.LengthSquared() < 1e-10f)
            return false;

        Vector3 direction = Vector3.Normalize(rayDirection);
        Vector3 axis = Vector3.Normalize(segmentAxis);
        Vector3 difference = rayOrigin - segmentStart;

        float alignment = Vector3.Dot(direction, axis);
        float rayOffset = Vector3.Dot(direction, difference);
        float axisOffset = Vector3.Dot(axis, difference);
        float denominator = 1f - alignment * alignment;
        if (denominator < 1e-5f)
            return false;

        float axisDistance = (axisOffset - alignment * rayOffset) / denominator;
        axisDistance = Math.Clamp(axisDistance, 0f, segmentLength);

        Vector3 closestOnSegment = segmentStart + axis * axisDistance;
        float closestRayDistance = Vector3.Dot(closestOnSegment - rayOrigin, direction);
        if (closestRayDistance < 0f || !float.IsFinite(closestRayDistance))
            return false;

        Vector3 closestOnRay = rayOrigin + direction * closestRayDistance;
        if (Vector3.DistanceSquared(closestOnRay, closestOnSegment) > hitRadius * hitRadius)
            return false;

        rayDistance = closestRayDistance;
        return true;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
