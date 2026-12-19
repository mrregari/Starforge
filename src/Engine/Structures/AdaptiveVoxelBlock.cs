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

/// <summary>A surviving leaf in an adaptive block's subdivision tree.</summary>
public sealed record AdaptiveVoxelNodeSnapshot(Vector3 Min, Vector3 Size, int Depth, float MaxIntegrity, float Integrity, bool Removed, byte SplitMask, AdaptiveVoxelNodeSnapshot[]? Children);

public sealed record AdaptiveVoxelBlockSnapshot(Vector3 Size, VoxelMaterial Material, float MinimumFragmentSize, int MaximumDepth, int MaximumNodeCount, int SubdivisionBudget, AdaptiveVoxelNodeSnapshot Root);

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
/// A compact, lazily subdivided block. Only the branch hit by damage or explicitly selected by a builder
/// is expanded. Axes are split independently, so thin and non-uniform blocks do not get needlessly sliced
/// along an axis that has already reached the minimum fragment size. This is data, not an ECS entity per voxel.
/// </summary>
/// <summary>Физические свойства сохранившейся voxel-геометрии одного legacy-блока.</summary>
public readonly record struct AdaptiveVoxelMassProperties(
    float Mass,
    Vector3 CenterOfMass,
    StructureInertiaTensor InertiaTensor,
    Vector3 BoundsMin,
    Vector3 BoundsMax);

public sealed class AdaptiveVoxelBlock
{
    public const int MaximumSupportedDepth = 8;
    public const int MaximumSupportedNodeCount = 65_535;
    public const int MaximumSupportedSubdivisionBudget = (MaximumSupportedNodeCount - 1) / 8;

    private const byte SplitX = 1;
    private const byte SplitY = 2;
    private const byte SplitZ = 4;

    private sealed class Node(Vector3 min, Vector3 size, int depth, float maxIntegrity, float integrity)
    {
        public Vector3 Min { get; } = min;
        public Vector3 Size { get; } = size;
        public int Depth { get; } = depth;
        public float MaxIntegrity { get; } = maxIntegrity;
        public float Integrity { get; set; } = integrity;
        public bool Removed { get; set; }
        public byte SplitMask { get; set; }
        public Node[]? Children { get; set; }
    }

    private Node _root;
    private int _nodeCount = 1;
    private int _remainingSubdivisionBudget;

    public AdaptiveVoxelBlock(
        Vector3 size,
        VoxelMaterial material,
        int maximumDepth = -1,
        int maximumNodeCount = MaximumSupportedNodeCount,
        int maximumSubdivisionBudget = MaximumSupportedSubdivisionBudget,
        float minimumFragmentSize = 1f,
        SubdivisionBudgetPool? sharedSubdivisionBudgetPool = null)
    {
        if (!IsPositiveFinite(size.X) || !IsPositiveFinite(size.Y) || !IsPositiveFinite(size.Z))
            throw new ArgumentOutOfRangeException(nameof(size), "Block dimensions must be positive finite values.");
        if (!material.IsValid)
            throw new ArgumentOutOfRangeException(nameof(material), "Voxel material properties are invalid.");
        if (maximumDepth is < -1 or > MaximumSupportedDepth)
            throw new ArgumentOutOfRangeException(nameof(maximumDepth));
        if (maximumNodeCount is < 1 or > MaximumSupportedNodeCount)
            throw new ArgumentOutOfRangeException(nameof(maximumNodeCount));
        if (maximumSubdivisionBudget is < 0 or > MaximumSupportedSubdivisionBudget)
            throw new ArgumentOutOfRangeException(nameof(maximumSubdivisionBudget));
        if (!IsPositiveFinite(minimumFragmentSize))
            throw new ArgumentOutOfRangeException(nameof(minimumFragmentSize));

        Size = size;
        Material = material;
        MinimumFragmentSize = minimumFragmentSize;

        // The longest axis determines the safety depth. Individual axes stop splitting as soon
        // as their own world-space size reaches MinimumFragmentSize.
        float longestDimension = Math.Max(size.X, Math.Max(size.Y, size.Z));
        double requiredDepth = Math.Ceiling(
            Math.Log2((double)longestDimension) - Math.Log2((double)minimumFragmentSize));
        int naturalDepth = requiredDepth >= MaximumSupportedDepth
            ? MaximumSupportedDepth
            : Math.Max(0, (int)requiredDepth);
        MaximumDepth = maximumDepth < 0 ? naturalDepth : maximumDepth;

        MaximumNodeCount = maximumNodeCount;
        SubdivisionBudget = maximumSubdivisionBudget;
        _remainingSubdivisionBudget = maximumSubdivisionBudget;
        SharedSubdivisionBudgetPool = sharedSubdivisionBudgetPool;

        float volume = size.X * size.Y * size.Z;
        float maxIntegrity = volume * material.IntegrityPerUnitVolume;
        if (!float.IsFinite(maxIntegrity) || maxIntegrity <= 0f)
            throw new ArgumentOutOfRangeException(nameof(size), "Block volume and material integrity exceed supported limits.");

        _root = new Node(Vector3.Zero, Vector3.One, 0, maxIntegrity, maxIntegrity);
    }

    /// <summary>Physical dimensions in world units.</summary>
    public Vector3 Size { get; }
    public VoxelMaterial Material { get; }
    public float MinimumFragmentSize { get; }
    public int MaximumDepth { get; }
    public int MaximumNodeCount { get; }
    public int SubdivisionBudget { get; }
    public int RemainingSubdivisionBudget => _remainingSubdivisionBudget;
    /// <summary>Optional budget shared by multiple blocks in one structure or simulation scope.</summary>
    public SubdivisionBudgetPool? SharedSubdivisionBudgetPool { get; }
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
    public AdaptiveVoxelBlockSnapshot CaptureSnapshot() => new(
        Size, Material, MinimumFragmentSize, MaximumDepth, MaximumNodeCount,
        SubdivisionBudget, CaptureNode(_root));

    /// <summary>
    /// Вычисляет массу, центр масс, тензор инерции и границы только сохранившихся voxel-листьев.
    /// Тензор возвращается относительно центра масс блока, в его локальных осях.
    /// </summary>
    public AdaptiveVoxelMassProperties CalculateMassProperties()
    {
        Vector3 centerOfMass = CenterOfMass;
        double totalMass = 0d;
        StructureInertiaTensor inertia = StructureInertiaTensor.Zero;
        Vector3 boundsMin = new(float.PositiveInfinity);
        Vector3 boundsMax = new(float.NegativeInfinity);
        bool hasBounds = false;

        void Visit(Node node)
        {
            if (node.Removed)
                return;

            if (node.Children is { } children)
            {
                foreach (Node child in children)
                    Visit(child);
                return;
            }

            Vector3 leafSize = node.Size * Size;
            Vector3 leafMin = node.Min * Size;
            Vector3 leafMax = leafMin + leafSize;
            Vector3 leafCenter = leafMin + leafSize * 0.5f;
            double leafMass = (double)leafSize.X * leafSize.Y * leafSize.Z * Material.Density;
            if (leafMass <= 0d)
                return;

            inertia += StructureInertiaTensor.ForBox(leafMass, leafSize)
                .AddParallelAxis(leafMass, leafCenter - centerOfMass);
            totalMass += leafMass;
            boundsMin = hasBounds ? Vector3.Min(boundsMin, leafMin) : leafMin;
            boundsMax = hasBounds ? Vector3.Max(boundsMax, leafMax) : leafMax;
            hasBounds = true;
        }

        Visit(_root);
        return new AdaptiveVoxelMassProperties(
            (float)totalMass,
            centerOfMass,
            inertia,
            hasBounds ? boundsMin : Vector3.Zero,
            hasBounds ? boundsMax : Vector3.Zero);
    }

    public static AdaptiveVoxelBlock RestoreSnapshot(
        AdaptiveVoxelBlockSnapshot snapshot,
        SubdivisionBudgetPool? sharedSubdivisionBudgetPool = null,
        VoxelMaterial? expectedMaterial = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (expectedMaterial is { } expected && snapshot.Material != expected)
            throw new InvalidDataException("Материал адаптивного блока не совпадает с определением блока.");
        if (snapshot.Root is null || snapshot.Root.Min != Vector3.Zero || snapshot.Root.Size != Vector3.One)
            throw new InvalidDataException("Корневой voxel-узел должен занимать весь блок.");

        AdaptiveVoxelBlock restored;
        try
        {
            restored = new AdaptiveVoxelBlock(snapshot.Size, snapshot.Material, snapshot.MaximumDepth,
                snapshot.MaximumNodeCount, snapshot.SubdivisionBudget, snapshot.MinimumFragmentSize, sharedSubdivisionBudgetPool);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new InvalidDataException("Настройки adaptive voxel tree выходят за допустимые пределы.", exception);
        }
        float expectedRootIntegrity = snapshot.Size.X * snapshot.Size.Y * snapshot.Size.Z
            * snapshot.Material.IntegrityPerUnitVolume;
        if (!float.IsFinite(expectedRootIntegrity)
            || Math.Abs(snapshot.Root.MaxIntegrity - expectedRootIntegrity) > Math.Max(1e-4f, expectedRootIntegrity * 1e-4f))
            throw new InvalidDataException("Корневой voxel-узел содержит неверный запас целостности.");

        int nodeCount = 0, splitCount = 0;
        Node root = RestoreNode(snapshot.Root, snapshot, 0, ref nodeCount, ref splitCount);
        if (splitCount > snapshot.SubdivisionBudget)
            throw new InvalidDataException("Дерево адаптивного блока превышает subdivision budget.");
        if (sharedSubdivisionBudgetPool is not null && splitCount > 0
            && !sharedSubdivisionBudgetPool.TryConsume(splitCount))
            throw new InvalidDataException("Общего subdivision budget недостаточно для восстановления дерева.");

        restored._root = root;
        restored._nodeCount = nodeCount;
        restored._remainingSubdivisionBudget = snapshot.SubdivisionBudget - splitCount;
        return restored;
    }

    /// <summary>Поворачивает локальную voxel-геометрию на целое число четверть-оборотов.</summary>
    public void RotateQuarterTurns(BlockRotationAxis axis, int quarterTurns)
    {
        if (!Enum.IsDefined(axis) || quarterTurns is < -3 or > 3)
            throw new ArgumentOutOfRangeException(nameof(quarterTurns));
        int turns = (quarterTurns % 4 + 4) % 4;
        for (int i = 0; i < turns; i++)
            _root = RotateNode(_root, axis);
    }

    private static Node RotateNode(Node node, BlockRotationAxis axis)
    {
        Vector3 min;
        Vector3 size;
        byte splitMask;
        switch (axis)
        {
            case BlockRotationAxis.X:
                min = new Vector3(node.Min.X, 1f - node.Min.Z - node.Size.Z, node.Min.Y);
                size = new Vector3(node.Size.X, node.Size.Z, node.Size.Y);
                splitMask = (byte)((node.SplitMask & 1) | ((node.SplitMask & 2) << 1) | ((node.SplitMask & 4) >> 1));
                break;
            case BlockRotationAxis.Y:
                min = new Vector3(node.Min.Z, node.Min.Y, 1f - node.Min.X - node.Size.X);
                size = new Vector3(node.Size.Z, node.Size.Y, node.Size.X);
                splitMask = (byte)(((node.SplitMask & 1) << 2) | (node.SplitMask & 2) | ((node.SplitMask & 4) >> 2));
                break;
            case BlockRotationAxis.Z:
                min = new Vector3(1f - node.Min.Y - node.Size.Y, node.Min.X, node.Min.Z);
                size = new Vector3(node.Size.Y, node.Size.X, node.Size.Z);
                splitMask = (byte)(((node.SplitMask & 1) << 1) | ((node.SplitMask & 2) >> 1) | (node.SplitMask & 4));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(axis));
        }

        var rotated = new Node(min, size, node.Depth, node.MaxIntegrity, node.Integrity)
        {
            Removed = node.Removed,
            SplitMask = splitMask,
        };
        if (node.Children is not { } children)
            return rotated;

        rotated.Children = new Node[children.Length];
        foreach (Node child in children)
        {
            Node rotatedChild = RotateNode(child, axis);
            int childIndex = GetChildIndex(rotated, rotatedChild.Min + rotatedChild.Size * 0.5f);
            rotated.Children[childIndex] = rotatedChild;
        }

        return rotated;
    }

    private static AdaptiveVoxelNodeSnapshot CaptureNode(Node node) => new(
        node.Min, node.Size, node.Depth, node.MaxIntegrity, node.Integrity,
        node.Removed, node.SplitMask, node.Children?.Select(CaptureNode).ToArray());

    private static Node RestoreNode(AdaptiveVoxelNodeSnapshot snapshot, AdaptiveVoxelBlockSnapshot owner,
        int expectedDepth, ref int nodeCount, ref int splitCount)
    {
        if (++nodeCount > owner.MaximumNodeCount || snapshot.Depth != expectedDepth
            || expectedDepth > owner.MaximumDepth
            || !IsFinitePositive(snapshot.Size.X) || !IsFinitePositive(snapshot.Size.Y) || !IsFinitePositive(snapshot.Size.Z)
            || !IsFiniteNonNegative(snapshot.Min.X) || !IsFiniteNonNegative(snapshot.Min.Y) || !IsFiniteNonNegative(snapshot.Min.Z)
            || !float.IsFinite(snapshot.MaxIntegrity) || snapshot.MaxIntegrity <= 0f
            || !float.IsFinite(snapshot.Integrity) || snapshot.Integrity < 0f || snapshot.Integrity > snapshot.MaxIntegrity
            || snapshot.Min.X + snapshot.Size.X > 1.00001f
            || snapshot.Min.Y + snapshot.Size.Y > 1.00001f
            || snapshot.Min.Z + snapshot.Size.Z > 1.00001f)
            throw new InvalidDataException("Узел adaptive voxel tree содержит недопустимые значения.");

        var node = new Node(snapshot.Min, snapshot.Size, snapshot.Depth, snapshot.MaxIntegrity, snapshot.Integrity)
        {
            Removed = snapshot.Removed,
            SplitMask = snapshot.SplitMask
        };
        if (snapshot.Removed)
        {
            if (snapshot.Children is { Length: > 0 } || snapshot.Integrity != 0f || snapshot.SplitMask != 0)
                throw new InvalidDataException("Удалённый voxel-узел не может иметь потомков или целостность.");
            return node;
        }
        if (snapshot.Children is not { } children)
        {
            if (snapshot.Integrity <= 0f || snapshot.SplitMask != 0)
                throw new InvalidDataException("Лист adaptive voxel tree содержит split mask без потомков.");
            return node;
        }
        if (snapshot.SplitMask is 0 or > 7 || snapshot.Integrity != 0f || expectedDepth >= owner.MaximumDepth)
            throw new InvalidDataException("Внутренний узел adaptive voxel tree некорректен.");

        int splitAxes = System.Numerics.BitOperations.PopCount((uint)snapshot.SplitMask);
        int expectedChildren = 1 << splitAxes;
        if (children.Length != expectedChildren)
            throw new InvalidDataException("Количество дочерних voxel-узлов не соответствует split mask.");

        Vector3 childSize = new(
            (snapshot.SplitMask & 1) != 0 ? snapshot.Size.X * 0.5f : snapshot.Size.X,
            (snapshot.SplitMask & 2) != 0 ? snapshot.Size.Y * 0.5f : snapshot.Size.Y,
            (snapshot.SplitMask & 4) != 0 ? snapshot.Size.Z * 0.5f : snapshot.Size.Z);
        float childMaxIntegrity = snapshot.MaxIntegrity / expectedChildren;
        splitCount++;
        node.Children = new Node[children.Length];
        for (int i = 0; i < children.Length; i++)
        {
            int bit = 0, x = 0, y = 0, z = 0;
            if ((snapshot.SplitMask & 1) != 0) x = (i >> bit++) & 1;
            if ((snapshot.SplitMask & 2) != 0) y = (i >> bit++) & 1;
            if ((snapshot.SplitMask & 4) != 0) z = (i >> bit) & 1;
            Vector3 expectedMin = snapshot.Min + new Vector3(x * childSize.X, y * childSize.Y, z * childSize.Z);
            if (Vector3.DistanceSquared(children[i].Min, expectedMin) > 1e-8f
                || Vector3.DistanceSquared(children[i].Size, childSize) > 1e-8f
                || Math.Abs(children[i].MaxIntegrity - childMaxIntegrity) > Math.Max(1e-4f, childMaxIntegrity * 1e-4f))
                throw new InvalidDataException("Геометрия дочернего voxel-узла не соответствует родителю.");
            node.Children[i] = RestoreNode(children[i], owner, expectedDepth + 1, ref nodeCount, ref splitCount);
        }
        return node;
    }

    private static bool IsFinitePositive(float value) => float.IsFinite(value) && value > 0f;
    private static bool IsFiniteNonNegative(float value) => float.IsFinite(value) && value >= 0f;


    /// <summary>
    /// Applies a localized impact. The hit point uses normalized block-local coordinates [0,1].
    /// Material hardness reduces effective damage. When a leaf crosses its fracture reserve, only
    /// that leaf is subdivided and the impact continues into the child containing the hit point.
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
    /// Repeated calls refine that region without touching its neighbors.
    /// </summary>
    public bool TrySplitAt(Vector3 normalizedPoint)
    {
        ValidateHitPoint(normalizedPoint);
        return SplitLeafAt(_root, normalizedPoint);
    }

    /// <summary>Returns whether the normalized point still contains material.</summary>
    public bool ContainsMaterial(Vector3 normalizedPoint)
    {
        ValidateHitPoint(normalizedPoint);
        return ContainsMaterial(_root, normalizedPoint);
    }

    private static bool ContainsMaterial(Node node, Vector3 point)
    {
        if (node.Removed)
            return false;
        if (node.Children is not { } children)
            return true;

        return ContainsMaterial(children[GetChildIndex(node, point)], point);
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
            destroyedNormalizedVolume += NormalizedVolume(node.Size);
        }
    }

    private bool SplitLeafAt(Node node, Vector3 point)
    {
        if (node.Removed)
            return false;

        if (node.Children is { } children)
            return SplitLeafAt(children[GetChildIndex(node, point)], point);

        if (node.Depth >= MaximumDepth)
            return false;

        return Split(node);
    }

    private bool Split(Node node)
    {
        if (node.Children is not null || node.Removed || _remainingSubdivisionBudget <= 0)
            return false;

        byte splitMask = GetSplitMask(node.Size);
        if (splitMask == 0)
            return false;

        int splitAxes =
            ((splitMask & SplitX) != 0 ? 1 : 0)
            + ((splitMask & SplitY) != 0 ? 1 : 0)
            + ((splitMask & SplitZ) != 0 ? 1 : 0);
        int childCount = 1 << splitAxes;

        // The node budget is a hard allocation guard; the subdivision budget is the gameplay/detail reserve.
        if (_nodeCount > MaximumNodeCount - childCount)
            return false;
        if (SharedSubdivisionBudgetPool is not null && !SharedSubdivisionBudgetPool.TryConsume())
            return false;

        Vector3 childSize = new(
            (splitMask & SplitX) != 0 ? node.Size.X * 0.5f : node.Size.X,
            (splitMask & SplitY) != 0 ? node.Size.Y * 0.5f : node.Size.Y,
            (splitMask & SplitZ) != 0 ? node.Size.Z * 0.5f : node.Size.Z);

        var children = new Node[childCount];
        float childMaxIntegrity = node.MaxIntegrity / childCount;
        float childIntegrity = node.Integrity / childCount;

        for (int childIndex = 0; childIndex < childCount; childIndex++)
        {
            int bit = 0;
            int x = 0, y = 0, z = 0;

            if ((splitMask & SplitX) != 0) x = (childIndex >> bit++) & 1;
            if ((splitMask & SplitY) != 0) y = (childIndex >> bit++) & 1;
            if ((splitMask & SplitZ) != 0) z = (childIndex >> bit) & 1;

            Vector3 offset = new(x * childSize.X, y * childSize.Y, z * childSize.Z);
            children[childIndex] = new Node(
                node.Min + offset,
                childSize,
                node.Depth + 1,
                childMaxIntegrity,
                childIntegrity);
        }

        node.SplitMask = splitMask;
        node.Children = children;
        node.Integrity = 0f;
        _nodeCount += childCount;
        _remainingSubdivisionBudget--;
        return true;
    }

    private byte GetSplitMask(Vector3 normalizedSize)
    {
        byte mask = 0;
        if (normalizedSize.X * Size.X > MinimumFragmentSize) mask |= SplitX;
        if (normalizedSize.Y * Size.Y > MinimumFragmentSize) mask |= SplitY;
        if (normalizedSize.Z * Size.Z > MinimumFragmentSize) mask |= SplitZ;
        return mask;
    }

    private static int GetChildIndex(Node node, Vector3 point)
    {
        Vector3 midpoint = node.Min + node.Size * 0.5f;
        int bit = 0;
        int index = 0;

        if ((node.SplitMask & SplitX) != 0)
        {
            if (point.X >= midpoint.X) index |= 1 << bit;
            bit++;
        }
        if ((node.SplitMask & SplitY) != 0)
        {
            if (point.Y >= midpoint.Y) index |= 1 << bit;
            bit++;
        }
        if ((node.SplitMask & SplitZ) != 0 && point.Z >= midpoint.Z)
            index |= 1 << bit;

        return index;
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
