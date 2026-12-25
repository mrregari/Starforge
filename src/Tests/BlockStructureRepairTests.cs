using System.Numerics;
using Engine.Prototypes;
using Engine.Structures;
using Engine.World;
using GameShared.Content;
using Xunit;

namespace Starforge.Tests;

public sealed class BlockStructureRepairTests
{
    private static BlockRegistry CreateRegistry()
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml("""
            id: core
            name: Core
            components:
              - type: shipBlock
                properties:
                  mass: "10"
                  maxHealth: "100"
                  isCore: "true"
            """);
        prototypes.LoadYaml("""
            id: hull
            name: Hull
            components:
              - type: shipBlock
                properties:
                  mass: "2"
                  maxHealth: "100"
            """);

        return BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());
    }

    private static BlockStructure CreateStructure()
    {
        var structure = new BlockStructure("repair-test", 3, 1, 1, CreateRegistry());
        Assert.True(structure.PlaceBlockAt(0, 0, 0, "hull"));
        Assert.True(structure.PlaceBlockAt(2, 0, 0, "hull"));
        return structure;
    }

    [Fact]
    public void RepairScalarDamage_UsesHealthBudgetAndRestoresLegacyBlocksWithoutOverhealing()
    {
        BlockStructure structure = CreateStructure();

        Vector3 targetCenter = structure.CellToLocal(0, 0, 0);
        Assert.Equal(DamageOutcome.Damaged, structure.DamageBlockFromRayScalar(
            targetCenter - Vector3.UnitX * 2f,
            Vector3.UnitX,
            reach: 4f,
            amount: 25f,
            out BlockRaycastHit hit));
        Assert.Equal((0, 0, 0), (hit.X, hit.Y, hit.Z));
        Assert.Equal((ushort)75, structure.Grid.GetBlock(0, 0, 0).Health);

        ScalarBlockRepairResult partial = structure.RepairScalarDamage(maximumHealthToRestore: 10);
        Assert.Equal(1, partial.RepairedBlocks);
        Assert.Equal(10, partial.RestoredHealth);
        Assert.Equal(0, partial.SkippedAdaptiveBlocks);
        Assert.Equal((ushort)85, structure.Grid.GetBlock(0, 0, 0).Health);
        Assert.Equal(285, structure.Stats.TotalHealth);

        ScalarBlockRepairResult complete = structure.RepairScalarDamage(maximumHealthToRestore: 1_000);
        Assert.Equal(1, complete.RepairedBlocks);
        Assert.Equal(15, complete.RestoredHealth);
        Assert.Equal((ushort)100, structure.Grid.GetBlock(0, 0, 0).Health);
        Assert.Equal(300, structure.Stats.TotalHealth);
        Assert.Equal(default, structure.RepairScalarDamage(maximumHealthToRestore: 1_000));
    }

    [Fact]
    public void RepairScalarDamage_SkipsAdaptiveVoxelBlocksInsteadOfClaimingTheyAreRepaired()
    {
        BlockStructure structure = CreateStructure();

        Assert.Equal(DamageOutcome.Damaged, structure.DamageBlock(
            0, 0, 0,
            new Vector3(0.1f, 0.1f, 0.1f),
            amount: 20));
        Assert.True(structure.TryGetAdaptiveBlock(0, 0, 0, out AdaptiveVoxelBlock before));
        int leavesBefore = before.LeafCount;
        int healthBefore = structure.Grid.GetBlock(0, 0, 0).Health;

        ScalarBlockRepairResult result = structure.RepairScalarDamage(maximumHealthToRestore: 1_000);

        Assert.Equal(0, result.RepairedBlocks);
        Assert.Equal(0, result.RestoredHealth);
        Assert.Equal(1, result.SkippedAdaptiveBlocks);
        Assert.Equal(healthBefore, structure.Grid.GetBlock(0, 0, 0).Health);
        Assert.True(structure.TryGetAdaptiveBlock(0, 0, 0, out AdaptiveVoxelBlock after));
        Assert.Equal(leavesBefore, after.LeafCount);
    }

    [Fact]
    public void RepairScalarDamage_RepairsFreeformSpatialBlocks()
    {
        BlockStructure structure = CreateStructure();
        ushort hullId = structure.Registry.Get("hull").Id;
        var placement = new SpatialBlockPlacement(
            hullId,
            new BlockInstanceGeometry(Vector3.UnitY, BlockDimensions.Unit, Quaternion.Identity));
        Assert.True(structure.TryPlaceSpatialBlocks([placement], out long[] ids));
        long instanceId = Assert.Single(ids);

        Assert.Equal(DamageOutcome.Damaged, structure.DamageSpatialBlock(
            instanceId, Vector3.UnitY, amount: 25f));
        Assert.True(structure.TryGetSpatialBlock(instanceId, out SpatialBlock damaged));
        Assert.Equal((ushort)75, damaged.Block.Health);

        ScalarBlockRepairResult result = structure.RepairScalarDamage(maximumHealthToRestore: 25);

        Assert.Equal(1, result.RepairedBlocks);
        Assert.Equal(25, result.RestoredHealth);
        Assert.Equal(0, result.SkippedAdaptiveBlocks);
        Assert.True(structure.TryGetSpatialBlock(instanceId, out SpatialBlock repaired));
        Assert.Equal((ushort)100, repaired.Block.Health);
    }
}
