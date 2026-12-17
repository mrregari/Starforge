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
        var block = new AdaptiveVoxelBlock(new Vector3(4f), StandardMaterial, maximumDepth: 3);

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
}
