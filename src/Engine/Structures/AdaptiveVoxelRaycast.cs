using System.Numerics;

namespace Engine.Structures;

/// <summary>Ray intersection against surviving adaptive leaves without changing the block's subdivision tree.</summary>
public static class AdaptiveVoxelRaycast
{
    /// <summary>
    /// Finds the nearest surviving fragment hit. The ray origin is relative to the block's minimum corner.
    /// Direction must be normalized; maxDistance and the returned distance use world units.
    /// </summary>
    public static bool TryRaycast(
        AdaptiveVoxelBlock block,
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        out Vector3 hitPoint,
        out Vector3 hitNormal,
        out float hitDistance)
    {
        ArgumentNullException.ThrowIfNull(block);
        hitPoint = default;
        hitNormal = default;
        hitDistance = 0f;

        if (!IsFinite(origin) || !IsFinite(direction)
            || direction.LengthSquared() < 1e-12f
            || !float.IsFinite(maxDistance) || maxDistance < 0f)
            return false;

        direction = Vector3.Normalize(direction);
        float nearest = maxDistance;
        bool found = false;

        // Snapshot allocation is acceptable for this first correctness pass. The tree API will later expose
        // a non-allocating visitor for high-frequency projectile queries.
        foreach (VoxelLeaf leaf in block.GetLeaves())
        {
            Vector3 min = leaf.NormalizedMin * leaf.BlockSize;
            Vector3 max = min + leaf.WorldSize;
            if (!IntersectAabb(origin, direction, min, max, out float distance, out Vector3 normal)
                || distance > nearest)
                continue;

            nearest = distance;
            hitNormal = normal;
            found = true;
        }

        if (!found)
            return false;

        hitDistance = nearest;
        hitPoint = origin + direction * nearest;
        return true;
    }

    private static bool IntersectAabb(
        Vector3 origin,
        Vector3 direction,
        Vector3 min,
        Vector3 max,
        out float distance,
        out Vector3 normal)
    {
        float near = float.NegativeInfinity;
        float far = float.PositiveInfinity;
        Vector3 nearNormal = Vector3.Zero;
        Vector3 farNormal = Vector3.Zero;

        if (!IntersectAxis(origin.X, direction.X, min.X, max.X, Vector3.UnitX,
                ref near, ref far, ref nearNormal, ref farNormal)
            || !IntersectAxis(origin.Y, direction.Y, min.Y, max.Y, Vector3.UnitY,
                ref near, ref far, ref nearNormal, ref farNormal)
            || !IntersectAxis(origin.Z, direction.Z, min.Z, max.Z, Vector3.UnitZ,
                ref near, ref far, ref nearNormal, ref farNormal)
            || far < 0f)
        {
            distance = 0f;
            normal = Vector3.Zero;
            return false;
        }

        if (near >= 0f)
        {
            distance = near;
            normal = nearNormal;
        }
        else
        {
            distance = far;
            normal = farNormal;
        }

        return float.IsFinite(distance);
    }

    private static bool IntersectAxis(
        float origin,
        float direction,
        float min,
        float max,
        Vector3 axis,
        ref float near,
        ref float far,
        ref Vector3 nearNormal,
        ref Vector3 farNormal)
    {
        if (MathF.Abs(direction) < 1e-8f)
            return origin >= min && origin <= max;

        float first = (min - origin) / direction;
        float second = (max - origin) / direction;
        Vector3 firstNormal = -axis;
        Vector3 secondNormal = axis;
        if (first > second)
        {
            (first, second) = (second, first);
            (firstNormal, secondNormal) = (secondNormal, firstNormal);
        }

        if (first > near)
        {
            near = first;
            nearNormal = firstNormal;
        }

        if (second < far)
        {
            far = second;
            farNormal = secondNormal;
        }

        return near <= far;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
