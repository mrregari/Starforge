using System.Numerics;

namespace Engine.Structures;

/// <summary>Axis-aligned collision queries against the surviving material of an adaptive block.</summary>
public static class AdaptiveVoxelCollision
{
    /// <summary>
    /// Tests an AABB in block-local world units (block bounds are [0, Size]).
    /// Removed fragments do not participate in collision.
    /// </summary>
    public static bool IntersectsAabb(
        AdaptiveVoxelBlock block,
        Vector3 queryMin,
        Vector3 queryMax,
        out VoxelLeaf overlappingLeaf)
    {
        ArgumentNullException.ThrowIfNull(block);
        overlappingLeaf = default;
        if (!IsFinite(queryMin) || !IsFinite(queryMax)
            || queryMin.X > queryMax.X || queryMin.Y > queryMax.Y || queryMin.Z > queryMax.Z)
            return false;

        foreach (VoxelLeaf leaf in block.GetLeaves())
        {
            Vector3 leafMin = leaf.NormalizedMin * leaf.BlockSize;
            Vector3 leafMax = leafMin + leaf.WorldSize;
            if (queryMin.X < leafMax.X && queryMax.X > leafMin.X
                && queryMin.Y < leafMax.Y && queryMax.Y > leafMin.Y
                && queryMin.Z < leafMax.Z && queryMax.Z > leafMin.Z)
            {
                overlappingLeaf = leaf;
                return true;
            }
        }

        return false;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
