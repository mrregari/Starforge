using System.Numerics;
using Engine.Structures;
using Xunit;

namespace Starforge.Tests;

public sealed class AdaptiveVoxelFractureTests
{
    private static readonly VoxelMaterial StandardMaterial = new(
        Density: 2f,
        Hardness: 1f,
        IntegrityPerUnitVolume: 1f,
        FractureThreshold: 0.05f);

    [Fact]
    public void NewBlock_IsOneCompactLeafAndHasVolumeBasedMass()
    {
        var block = new AdaptiveVoxelBlock(new Vector3(4f), StandardMaterial);

        Assert.Equal(1, block.LeafCount);
        Assert.Equal(2, block.MaximumDepth);
        Assert.Equal(0, block.SplitNodeCount);
        Assert.Equal(64f, block.TotalVolume);
        Assert.Equal(128f, block.Mass);
        Assert.Equal(64f, block.MaxIntegrity);
        Assert.Equal(64f, block.RemainingIntegrity);
        Assert.Equal(64f, Assert.Single(block.GetLeaves()).Volume);
    }


    [Fact]
    public void DefaultDepthStopsAtOneWorldUnitForUnitSizedBlocks()
    {
        var block = new AdaptiveVoxelBlock(Vector3.One, StandardMaterial);

        Assert.Equal(0, block.MaximumDepth);
        Assert.False(block.TrySplitAt(new Vector3(0.5f)));
        Assert.Equal(1, block.LeafCount);
    }

    [Fact]
    public void SmallImpact_DamagesWholeLeafWithoutForcingSubdivision()
    {
        var block = new AdaptiveVoxelBlock(new Vector3(4f), StandardMaterial);

        VoxelDamageResult result = block.ApplyDamage(new Vector3(0.1f, 0.9f, 0.9f), 1f);

        Assert.Equal(0, result.NodesSplit);
        Assert.Equal(0, result.LeavesDestroyed);
        Assert.Equal(1, block.LeafCount);
        Assert.Equal(63f, block.RemainingIntegrity);
        Assert.Equal(64f, block.RemainingVolume);
    }

    [Fact]
    public void Impact_OnlySubdividesTheHitBranchAndDestroysLocalVolume()
    {
        var block = new AdaptiveVoxelBlock(new Vector3(4f), StandardMaterial, maximumDepth: 2);

        VoxelDamageResult result = block.ApplyDamage(new Vector3(0.1f, 0.1f, 0.1f), 4f);

        Assert.Equal(2, result.NodesSplit);
        Assert.Equal(1, result.LeavesDestroyed);
        Assert.Equal(1f, result.VolumeDestroyed, 5);
        Assert.Equal(63f, block.RemainingVolume, 5);
        Assert.Equal(126f, block.Mass, 5);
        Assert.Equal(14, block.LeafCount);
        Assert.Equal(2, block.SplitNodeCount);
        Assert.False(result.IsDestroyed);

        // Seven untouched octants remain large; only the struck octant was refined.
        Assert.Equal(7, block.GetLeaves().Count(leaf => leaf.Depth == 1));
        Assert.Equal(7, block.GetLeaves().Count(leaf => leaf.Depth == 2));
    }


    [Fact]
    public void RepeatedSmallHitsEventuallyFractureTheAccumulatedDamageRegion()
    {
        var block = new AdaptiveVoxelBlock(new Vector3(4f), StandardMaterial, maximumDepth: 3, minimumFragmentSize: 0.5f);

        for (int i = 0; i < 3; i++)
        {
            VoxelDamageResult lightHit = block.ApplyDamage(new Vector3(0.1f, 0.1f, 0.1f), 1f);
            Assert.Equal(0, lightHit.NodesSplit);
        }

        Assert.Equal(1, block.LeafCount);

        VoxelDamageResult fractureHit = block.ApplyDamage(new Vector3(0.1f, 0.1f, 0.1f), 1f);

        Assert.True(fractureHit.NodesSplit > 0);
        Assert.Equal(1, fractureHit.LeavesDestroyed);
        Assert.True(block.LeafCount > 1);
        Assert.True(block.RemainingVolume < block.TotalVolume);
    }

    [Fact]
    public void BuilderCanManuallySplitOnlyTheSelectedRegion()
    {
        var block = new AdaptiveVoxelBlock(new Vector3(4f), StandardMaterial, maximumDepth: 3);

        Assert.True(block.TrySplitAt(new Vector3(0.1f, 0.1f, 0.1f)));

        Assert.Equal(8, block.LeafCount);
        Assert.Equal(1, block.SplitNodeCount);

        Assert.True(block.TrySplitAt(new Vector3(0.1f, 0.1f, 0.1f)));

        Assert.Equal(15, block.LeafCount);
        Assert.Equal(2, block.SplitNodeCount);
        Assert.Equal(7, block.GetLeaves().Count(leaf => leaf.Depth == 1));
        Assert.Equal(8, block.GetLeaves().Count(leaf => leaf.Depth == 2));
    }

    [Fact]
    public void SplittingConservesMassVolumeAndIntegrityUntilMaterialIsRemoved()
    {
        var block = new AdaptiveVoxelBlock(new Vector3(4f), StandardMaterial);

        Assert.True(block.TrySplitAt(new Vector3(0.75f, 0.75f, 0.75f)));

        Assert.Equal(64f, block.RemainingVolume);
        Assert.Equal(128f, block.Mass);
        Assert.Equal(64f, block.RemainingIntegrity);
        Assert.Equal(64f, block.GetLeaves().Sum(leaf => leaf.MaxIntegrity));
    }


    [Fact]
    public void DestroyedCornerMovesCenterOfMassAwayFromTheMissingMaterial()
    {
        var block = new AdaptiveVoxelBlock(new Vector3(4f), StandardMaterial, maximumDepth: 2);
        Assert.Equal(new Vector3(2f), block.CenterOfMass);

        block.ApplyDamage(new Vector3(0.1f, 0.1f, 0.1f), 4f);

        float expectedAxis = (128f - 0.5f) / 63f;
        Assert.InRange(block.CenterOfMass.X, expectedAxis - 0.0001f, expectedAxis + 0.0001f);
        Assert.InRange(block.CenterOfMass.Y, expectedAxis - 0.0001f, expectedAxis + 0.0001f);
        Assert.InRange(block.CenterOfMass.Z, expectedAxis - 0.0001f, expectedAxis + 0.0001f);
    }

    [Fact]
    public void HarderMaterialReducesEffectiveDamageAndFractureDepth()
    {
        var hardMaterial = StandardMaterial with { Hardness = 2f };
        var block = new AdaptiveVoxelBlock(new Vector3(4f), hardMaterial, maximumDepth: 3);

        VoxelDamageResult result = block.ApplyDamage(new Vector3(0.5f), 4f);

        Assert.Equal(2f, result.EffectiveDamage);
        Assert.Equal(0, result.NodesSplit);
        Assert.Equal(62f, block.RemainingIntegrity);
        Assert.Equal(1, block.LeafCount);
    }

    [Fact]
    public void InvalidDimensionsMaterialDamageAndHitPointAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new AdaptiveVoxelBlock(Vector3.Zero, StandardMaterial));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new AdaptiveVoxelBlock(Vector3.One, StandardMaterial with { Density = 0f }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new AdaptiveVoxelBlock(Vector3.One, StandardMaterial, maximumDepth: AdaptiveVoxelBlock.MaximumSupportedDepth + 1));

        var block = new AdaptiveVoxelBlock(Vector3.One, StandardMaterial);
        Assert.Throws<ArgumentOutOfRangeException>(() => block.ApplyDamage(new Vector3(1.1f, 0f, 0f), 1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => block.ApplyDamage(Vector3.Zero, float.NaN));
    }


    [Fact]
    public void NodeBudgetPreventsUnboundedSubdivision()
    {
        var block = new AdaptiveVoxelBlock(
            new Vector3(4f),
            StandardMaterial,
            maximumDepth: 8,
            maximumNodeCount: 9);

        Assert.True(block.TrySplitAt(new Vector3(0.1f, 0.1f, 0.1f)));
        Assert.False(block.TrySplitAt(new Vector3(0.1f, 0.1f, 0.1f)));
        Assert.Equal(9, block.NodeCount);
        Assert.Equal(8, block.LeafCount);

        // A hit still damages the coarse leaf if the allocation budget prevents further refinement.
        VoxelDamageResult result = block.ApplyDamage(new Vector3(0.1f, 0.1f, 0.1f), 1f);
        Assert.Equal(0, result.NodesSplit);
        Assert.Equal(9, block.NodeCount);
    }

    [Fact]
    public void DestroyedLeafIsRemovedFromMassAndFurtherHitsDoNothing()
    {
        var block = new AdaptiveVoxelBlock(Vector3.One, StandardMaterial, maximumDepth: 0);

        VoxelDamageResult destroyed = block.ApplyDamage(new Vector3(0.5f), 2f);

        Assert.Equal(1, destroyed.LeavesDestroyed);
        Assert.True(destroyed.IsDestroyed);
        Assert.True(block.IsDestroyed);
        Assert.Equal(0f, block.RemainingVolume);
        Assert.Equal(0f, block.Mass);
        Assert.Equal(0, block.LeafCount);

        VoxelDamageResult later = block.ApplyDamage(new Vector3(0.5f), 100f);
        Assert.Equal(0, later.NodesSplit);
        Assert.Equal(0, later.LeavesDestroyed);
        Assert.Equal(0f, later.EffectiveDamage);
    }

    [Fact]
    public void NonUniformBlock_SplitsOnlyAxesAboveMinimumFragmentSize()
    {
        var block = new AdaptiveVoxelBlock(new Vector3(1f, 2f, 7f), StandardMaterial);

        Assert.Equal(3, block.MaximumDepth);
        Assert.True(block.TrySplitAt(new Vector3(0.1f, 0.1f, 0.1f)));

        Assert.Equal(4, block.LeafCount);
        Assert.All(block.GetLeaves(), leaf =>
        {
            Assert.Equal(1f, leaf.WorldSize.X);
            Assert.Equal(1f, leaf.WorldSize.Y);
            Assert.Equal(3.5f, leaf.WorldSize.Z);
        });
        Assert.Equal(14f, block.RemainingVolume);
        Assert.Equal(28f, block.Mass);
    }

    [Fact]
    public void NonPowerOfTwoDimensions_ReachConfiguredMinimumFragmentSize()
    {
        var block = new AdaptiveVoxelBlock(new Vector3(3f, 5f, 7f), StandardMaterial);

        Assert.True(block.TrySplitAt(new Vector3(0.1f, 0.1f, 0.1f)));
        Assert.True(block.TrySplitAt(new Vector3(0.1f, 0.1f, 0.1f)));
        Assert.True(block.TrySplitAt(new Vector3(0.1f, 0.1f, 0.1f)));
        Assert.False(block.TrySplitAt(new Vector3(0.1f, 0.1f, 0.1f)));

        VoxelLeaf[] finestLeaves = block.GetLeaves().Where(leaf => leaf.Depth == 3).ToArray();
        Assert.Equal(4, finestLeaves.Length);
        Assert.All(finestLeaves, leaf =>
        {
            Assert.True(leaf.WorldSize.X <= 1f);
            Assert.True(leaf.WorldSize.Y <= 1f);
            Assert.True(leaf.WorldSize.Z <= 1f);
        });
        Assert.Contains(block.GetLeaves(), leaf => leaf.Depth < 3);
        Assert.Equal(105f, block.RemainingVolume, 4);
        Assert.Equal(210f, block.Mass, 4);
    }

    [Fact]
    public void SubdivisionBudget_IsSharedByAllDescendantsAndStopsFurtherSplits()
    {
        var block = new AdaptiveVoxelBlock(
            new Vector3(4f),
            StandardMaterial,
            maximumDepth: 8,
            maximumSubdivisionBudget: 2);

        Assert.Equal(2, block.RemainingSubdivisionBudget);
        Assert.True(block.TrySplitAt(new Vector3(0.1f, 0.1f, 0.1f)));
        Assert.Equal(1, block.RemainingSubdivisionBudget);
        Assert.True(block.TrySplitAt(new Vector3(0.1f, 0.1f, 0.1f)));
        Assert.Equal(0, block.RemainingSubdivisionBudget);

        Assert.False(block.TrySplitAt(new Vector3(0.1f, 0.1f, 0.1f)));
        Assert.False(block.TrySplitAt(new Vector3(0.9f, 0.9f, 0.9f)));
        Assert.Equal(2, block.SplitNodeCount);
        Assert.Equal(0, block.RemainingSubdivisionBudget);
        Assert.Equal(64f, block.RemainingVolume);
        Assert.Equal(128f, block.Mass);
    }

    [Fact]
    public void ZeroSubdivisionBudget_DamagesCoarseLeafWithoutAllocatingChildren()
    {
        var block = new AdaptiveVoxelBlock(
            new Vector3(4f),
            StandardMaterial,
            maximumDepth: 8,
            maximumSubdivisionBudget: 0);

        VoxelDamageResult result = block.ApplyDamage(new Vector3(0.1f, 0.1f, 0.1f), 10f);

        Assert.Equal(0, result.NodesSplit);
        Assert.Equal(1, block.LeafCount);
        Assert.Equal(1, block.NodeCount);
        Assert.Equal(0, block.RemainingSubdivisionBudget);
        Assert.Equal(54f, block.RemainingIntegrity);
        Assert.False(block.IsDestroyed);
    }

    [Fact]
    public void CustomMinimumFragmentSize_ControlsSubdivisionResolution()
    {
        var block = new AdaptiveVoxelBlock(
            new Vector3(8f, 2f, 1f),
            StandardMaterial,
            minimumFragmentSize: 0.5f);

        Assert.True(block.TrySplitAt(new Vector3(0.1f, 0.1f, 0.1f)));
        Assert.All(block.GetLeaves(), leaf =>
        {
            Assert.Equal(4f, leaf.WorldSize.X);
            Assert.Equal(1f, leaf.WorldSize.Y);
            Assert.Equal(0.5f, leaf.WorldSize.Z);
        });
        Assert.Equal(8, block.LeafCount);
        Assert.Equal(8190, block.RemainingSubdivisionBudget);
    }

    [Fact]
    public void SharedSubdivisionPool_LimitsSplitsAcrossMultipleBlocks()
    {
        var pool = new SubdivisionBudgetPool(capacity: 1);
        var first = new AdaptiveVoxelBlock(
            new Vector3(4f),
            StandardMaterial,
            sharedSubdivisionBudgetPool: pool);
        var second = new AdaptiveVoxelBlock(
            new Vector3(4f),
            StandardMaterial,
            sharedSubdivisionBudgetPool: pool);

        Assert.True(first.TrySplitAt(new Vector3(0.1f, 0.1f, 0.1f)));
        Assert.Equal(0, pool.Remaining);
        Assert.Equal(1, pool.Consumed);

        Assert.False(second.TrySplitAt(new Vector3(0.1f, 0.1f, 0.1f)));
        Assert.Equal(1, first.SplitNodeCount);
        Assert.Equal(0, second.SplitNodeCount);
        Assert.Equal(1, second.LeafCount);
        Assert.Equal(AdaptiveVoxelBlock.MaximumSupportedSubdivisionBudget, second.RemainingSubdivisionBudget);
        Assert.Equal(0, pool.Remaining);
    }

    [Fact]
    public void SharedSubdivisionPool_RejectsInvalidCapacityAndConsumption()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SubdivisionBudgetPool(-1));

        var pool = new SubdivisionBudgetPool(2);
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.TryConsume(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.TryConsume(-1));
        Assert.True(pool.TryConsume(2));
        Assert.False(pool.TryConsume());
        Assert.Equal(0, pool.Remaining);
        Assert.Equal(2, pool.Consumed);
    }
    [Fact]
    public void CollisionQuery_IgnoresDestroyedFragmentAndFindsSurvivingMaterial()
    {
        var block = new AdaptiveVoxelBlock(
            Vector3.One,
            StandardMaterial,
            maximumDepth: 1,
            minimumFragmentSize: 0.5f);

        block.ApplyDamage(new Vector3(0.1f), 20f);

        Assert.False(AdaptiveVoxelCollision.IntersectsAabb(
            block,
            new Vector3(0.05f),
            new Vector3(0.2f),
            out _));

        Assert.True(AdaptiveVoxelCollision.IntersectsAabb(
            block,
            new Vector3(0.7f),
            new Vector3(0.9f),
            out VoxelLeaf overlappingLeaf));
        Assert.True(overlappingLeaf.Integrity > 0f);
    }

    [Fact]
    public void CollisionQuery_RejectsInvalidBounds()
    {
        var block = new AdaptiveVoxelBlock(Vector3.One, StandardMaterial);

        Assert.False(AdaptiveVoxelCollision.IntersectsAabb(
            block,
            new Vector3(0.8f),
            new Vector3(0.2f),
            out _));
    }

}
