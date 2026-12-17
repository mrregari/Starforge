using System.Numerics;

namespace Engine.Structures;

/// <summary>
/// Physical properties shared by every fragment of a block. Integrity is specified per world-volume unit;
/// splitting a node conserves both its remaining and maximum integrity.
/// </summary>
public readonly record struct VoxelMaterial(
    float Density,
    float Hardness,
    float IntegrityPerUnitVolume,
    float FractureThreshold = 0.05f)
{
    public bool IsValid =>
        float.IsFinite(Density) && Density > 0f
        && float.IsFinite(Hardness) && Hardness > 0f
        && float.IsFinite(IntegrityPerUnitVolume) && IntegrityPerUnitVolume > 0f
        && float.IsFinite(FractureThreshold) && FractureThreshold is > 0f and <= 1f;
}

/// <summary>A surviving leaf in an adaptive block's octree.</summary>
public readonly record struct VoxelLeaf(
    Vector3 NormalizedMin,
    Vector3 NormalizedSize,
    Vector3 BlockSize,
    int Depth,
    float Integrity,
    float MaxIntegrity)
{
    public Vector3 NormalizedCenter => NormalizedMin + NormalizedSize * 0.5f;
    public Vector3 WorldSize => new(
        NormalizedSize.X * BlockSize.X,
        NormalizedSize.Y * BlockSize.Y,
        NormalizedSize.Z * BlockSize.Z);
    public Vector3 WorldCenter => new(
        NormalizedCenter.X * BlockSize.X,
        NormalizedCenter.Y * BlockSize.Y,
        NormalizedCenter.Z * BlockSize.Z);
    public float Volume => WorldSize.X * WorldSize.Y * WorldSize.Z;
    public float IntegrityRatio => MaxIntegrity > 0f ? Integrity / MaxIntegrity : 0f;
}

/// <summary>Summary of one localized damage operation.</summary>
public readonly record struct VoxelDamageResult(
    float EffectiveDamage,
    float RemainingIntegrity,
    float MaxIntegrity,
    int NodesSplit,
    int LeavesDestroyed,
    float VolumeDestroyed,
    bool IsDestroyed);

/// <summary>
/// A compact, lazily subdivided block. The root is one solid volume; only the branch hit by damage
/// or explicitly selected by a builder is subdivided. Each split creates eight equal 3D octants.
/// This is data, not an ECS entity per voxel.
/// </summary>
public sealed class AdaptiveVoxelBlock
{
    public const int MaximumSupportedDepth = 8;
    public const int MaximumSupportedNodeCount = 65_535;
    private const float MinimumNormalizedVolume = 1e-12f;

    private sealed class Node(Vector3 min, Vector3 size, int depth, float maxIntegrity, float integrity)
    {
        public Vector3 Min { get; } = min;
        public Vector3 Size { get; } = size;
        public int Depth { get; } = depth;
        public float MaxIntegrity { get; } = maxIntegrity;
        public float Integrity { get; set; } = integrity;
        public bool Removed { get; set; }
        public Node[]? Children { get; set; }
    }

    private readonly Node _root;
    private int _nodeCount = 1;

    public AdaptiveVoxelBlock(Vector3 size, VoxelMaterial material, int maximumDepth = -1,
        int maximumNodeCount = MaximumSupportedNodeCount)
    {
        if (!IsPositiveFinite(size.X) || !IsPositiveFinite(size.Y) || !IsPositiveFinite(size.Z))
            throw new ArgumentOutOfRangeException(nameof(size), "Block dimensions must be positive finite values.");
        if (!material.IsValid)
            throw new ArgumentOutOfRangeException(nameof(material), "Voxel material properties are invalid.");
        if (maximumDepth is < -1 or > MaximumSupportedDepth)
            throw new ArgumentOutOfRangeException(nameof(maximumDepth));
        if (maximumNodeCount is < 1 or > MaximumSupportedNodeCount)
            throw new ArgumentOutOfRangeException(nameof(maximumNodeCount));

        Size = size;
        Material = material;
        // By default, stop at one-world-unit voxels. A caller may explicitly request finer detail.
        float smallestDimension = Math.Min(size.X, Math.Min(size.Y, size.Z));
        int naturalDepth = Math.Max(0, (int)MathF.Floor(MathF.Log2(smallestDimension)));
        MaximumDepth = maximumDepth < 0 ? Math.Min(naturalDepth, MaximumSupportedDepth) : maximumDepth;
        MaximumNodeCount = maximumNodeCount;
        float volume = size.X * size.Y * size.Z;
        float maxIntegrity = volume * material.IntegrityPerUnitVolume;
        if (!float.IsFinite(maxIntegrity) || maxIntegrity <= 0f)
            throw new ArgumentOutOfRangeException(nameof(size), "Block volume and material integrity exceed supported limits.");

        _root = new Node(Vector3.Zero, Vector3.One, 0, maxIntegrity, maxIntegrity);
    }

    /// <summary>Physical dimensions in world units.</summary>
    public Vector3 Size { get; }
    public VoxelMaterial Material { get; }
    public int MaximumDepth { get; }
    public int MaximumNodeCount { get; }
    public int NodeCount => _nodeCount;
    public float TotalVolume => Size.X * Size.Y * Size.Z;
    public float RemainingVolume => MeasureRemainingNormalizedVolume(_root) * TotalVolume;
    public float DestroyedVolume => Math.Max(0f, TotalVolume - RemainingVolume);
    public float MaxIntegrity => _root.MaxIntegrity;
    public float RemainingIntegrity => MeasureRemainingIntegrity(_root);
    public float Mass => RemainingVolume * Material.Density;
    public Vector3 CenterOfMass
    {
        get
        {
            float remainingNormalizedVolume = MeasureRemainingNormalizedVolume(_root);
            if (remainingNormalizedVolume <= 0f)
                return Vector3.Zero;

            Vector3 normalizedCenter = MeasureWeightedNormalizedCenter(_root) / remainingNormalizedVolume;
            return new Vector3(
                normalizedCenter.X * Size.X,
                normalizedCenter.Y * Size.Y,
                normalizedCenter.Z * Size.Z);
        }
    }
    public bool IsDestroyed => RemainingVolume <= 0f;
    public int LeafCount => CountLeaves(_root);
    public int SplitNodeCount => CountSplitNodes(_root);

    /// <summary>
    /// Applies a localized impact. The hit point uses normalized block-local coordinates [0,1].
    /// Damage is reduced by material hardness. If the impact would push a node below its remaining-strength
    /// reserve, only that node is split and the impact continues down the hit branch.
    /// </summary>
    public VoxelDamageResult ApplyDamage(Vector3 normalizedHitPoint, float incomingDamage)
    {
        ValidateHitPoint(normalizedHitPoint);
        if (!float.IsFinite(incomingDamage) || incomingDamage < 0f)
            throw new ArgumentOutOfRangeException(nameof(incomingDamage));
        if (incomingDamage == 0f || IsDestroyed)
            return CreateResult(0f, 0, 0f);

        float effectiveDamage = incomingDamage / Material.Hardness;
        if (!float.IsFinite(effectiveDamage))
            effectiveDamage = float.MaxValue;

        int splitCount = 0;
        int destroyedCount = 0;
        float destroyedNormalizedVolume = 0f;
        ApplyDamage(_root, normalizedHitPoint, effectiveDamage, ref splitCount, ref destroyedCount, ref destroyedNormalizedVolume);
        return CreateResult(effectiveDamage, splitCount, destroyedNormalizedVolume * TotalVolume, destroyedCount);
    }

    /// <summary>
    /// Manually subdivides the surviving leaf containing the given normalized point by one level.
    /// Repeated calls can refine that region without touching its neighbors.
    /// </summary>
    public bool TrySplitAt(Vector3 normalizedPoint)
    {
        ValidateHitPoint(normalizedPoint);
        return SplitLeafAt(_root, normalizedPoint);
    }

    /// <summary>Returns a snapshot of all surviving leaves; internal tree nodes are not exposed.</summary>
    public IReadOnlyList<VoxelLeaf> GetLeaves()
    {
        var leaves = new List<VoxelLeaf>(LeafCount);
        CollectLeaves(_root, leaves);
        return leaves;
    }

    private void ApplyDamage(
        Node node,
        Vector3 point,
        float damage,
        ref int splitCount,
        ref int destroyedCount,
        ref float destroyedNormalizedVolume)
    {
        if (node.Removed)
            return;

        if (node.Children is null
            && node.Depth < MaximumDepth
            && damage >= node.Integrity - node.MaxIntegrity * (1f - Material.FractureThreshold)
            && Split(node))
        {
            splitCount++;
        }

        if (node.Children is { } children)
        {
            int childIndex = GetChildIndex(node, point);
            ApplyDamage(children[childIndex], point, damage, ref splitCount, ref destroyedCount, ref destroyedNormalizedVolume);
            return;
        }

        float previousIntegrity = node.Integrity;
        node.Integrity = Math.Max(0f, node.Integrity - damage);
        if (previousIntegrity > 0f && node.Integrity <= 0f)
        {
            node.Removed = true;
            destroyedCount++;
            destroyedNormalizedVolume += node.Size.X * node.Size.Y * node.Size.Z;
        }
    }

    private bool SplitLeafAt(Node node, Vector3 point)
    {
        if (node.Removed)
            return false;

        if (node.Children is { } children)
            return SplitLeafAt(children[GetChildIndex(node, point)], point);

        if (node.Depth >= MaximumDepth || NormalizedVolume(node.Size) <= MinimumNormalizedVolume)
            return false;

        return Split(node);
    }

    private bool Split(Node node)
    {
        if (node.Children is not null || node.Removed || _nodeCount > MaximumNodeCount - 8)
            return false;

        Vector3 half = node.Size * 0.5f;
        float childMaxIntegrity = node.MaxIntegrity / 8f;
        float childIntegrity = node.Integrity / 8f;
        var children = new Node[8];

        for (int z = 0; z < 2; z++)
        for (int y = 0; y < 2; y++)
        for (int x = 0; x < 2; x++)
        {
            int index = x | (y << 1) | (z << 2);
            var offset = new Vector3(x * half.X, y * half.Y, z * half.Z);
            children[index] = new Node(node.Min + offset, half, node.Depth + 1, childMaxIntegrity, childIntegrity);
        }

        node.Children = children;
        node.Integrity = 0f;
        _nodeCount += 8;
        return true;
    }

    private static int GetChildIndex(Node node, Vector3 point)
    {
        Vector3 midpoint = node.Min + node.Size * 0.5f;
        int x = point.X >= midpoint.X ? 1 : 0;
        int y = point.Y >= midpoint.Y ? 1 : 0;
        int z = point.Z >= midpoint.Z ? 1 : 0;
        return x | (y << 1) | (z << 2);
    }

    private void CollectLeaves(Node node, List<VoxelLeaf> leaves)
    {
        if (node.Removed)
            return;

        if (node.Children is not { } children)
        {
            leaves.Add(new VoxelLeaf(node.Min, node.Size, Size, node.Depth, node.Integrity, node.MaxIntegrity));
            return;
        }

        foreach (Node child in children)
            CollectLeaves(child, leaves);
    }

    private static float MeasureRemainingNormalizedVolume(Node node)
    {
        if (node.Removed)
            return 0f;
        if (node.Children is not { } children)
            return NormalizedVolume(node.Size);

        float volume = 0f;
        foreach (Node child in children)
            volume += MeasureRemainingNormalizedVolume(child);
        return volume;
    }

    private static Vector3 MeasureWeightedNormalizedCenter(Node node)
    {
        if (node.Removed)
            return Vector3.Zero;
        if (node.Children is not { } children)
        {
            float volume = NormalizedVolume(node.Size);
            return (node.Min + node.Size * 0.5f) * volume;
        }

        Vector3 weightedCenter = Vector3.Zero;
        foreach (Node child in children)
            weightedCenter += MeasureWeightedNormalizedCenter(child);
        return weightedCenter;
    }

    private static float MeasureRemainingIntegrity(Node node)
    {
        if (node.Removed)
            return 0f;
        if (node.Children is not { } children)
            return node.Integrity;

        float integrity = 0f;
        foreach (Node child in children)
            integrity += MeasureRemainingIntegrity(child);
        return integrity;
    }

    private static int CountLeaves(Node node)
    {
        if (node.Removed)
            return 0;
        if (node.Children is not { } children)
            return 1;

        int count = 0;
        foreach (Node child in children)
            count += CountLeaves(child);
        return count;
    }

    private static int CountSplitNodes(Node node)
    {
        if (node.Children is not { } children)
            return 0;

        int count = 1;
        foreach (Node child in children)
            count += CountSplitNodes(child);
        return count;
    }

    private VoxelDamageResult CreateResult(
        float effectiveDamage,
        int splitCount,
        float destroyedVolume,
        int destroyedCount = 0) =>
        new(effectiveDamage, RemainingIntegrity, MaxIntegrity, splitCount, destroyedCount, destroyedVolume, IsDestroyed);

    private static float NormalizedVolume(Vector3 size) => size.X * size.Y * size.Z;

    private static void ValidateHitPoint(Vector3 point)
    {
        if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || !float.IsFinite(point.Z)
            || point.X is < 0f or > 1f || point.Y is < 0f or > 1f || point.Z is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(point), "Hit point must be normalized to the [0,1] block-local range.");
    }

    private static bool IsPositiveFinite(float value) => float.IsFinite(value) && value > 0f;
}
