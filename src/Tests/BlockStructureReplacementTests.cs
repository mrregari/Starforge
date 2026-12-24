using System.Numerics;
using Engine.Prototypes;
using Engine.Structures;
using Engine.World;
using GameShared.Content;
using GameShared.Systems;
using Xunit;

namespace Starforge.Tests;

public sealed class BlockStructureReplacementTests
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
                  canResize: "false"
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
        prototypes.LoadYaml("""
            id: reinforced_hull
            name: Reinforced Hull
            components:
              - type: shipBlock
                properties:
                  mass: "3"
                  maxHealth: "200"
            """);
        return BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());
    }

    private static BlockStructure CreateStructure() =>
        new("replacement-test", 5, 5, 5, CreateRegistry());

    private static SpatialBlockPlacement MakePlacement(
        BlockStructure structure,
        Vector3 center,
        BlockShapeKind? shapeOverride = null) =>
        new(
            structure.Registry.Get("hull").Id,
            new BlockInstanceGeometry(center, BlockDimensions.Unit, Quaternion.Identity),
            shapeOverride);

    [Fact]
    public void ReplacesLegacyBlockAndPreservesIntegrityRatioAcrossUndoRedo()
    {
        var structure = CreateStructure();
        var cell = (X: structure.Core.X + 1, Y: structure.Core.Y, Z: structure.Core.Z);
        ushort oldId = structure.Registry.Get("hull").Id;
        ushort newId = structure.Registry.Get("reinforced_hull").Id;
        Assert.True(structure.PlaceBlockAt(cell.X, cell.Y, cell.Z, "hull"));
        Assert.True(structure.TryExecuteBuilderEdit(
            () => structure.TryRotateBlocks([cell], cell, BlockRotationAxis.Y, quarterTurns: 1)));
        Assert.True(structure.TryGetLegacySpatialBlock(cell.X, cell.Y, cell.Z, out SpatialBlock beforeSpatial));
        Assert.NotEqual(Quaternion.Identity, beforeSpatial.Geometry.Orientation);
        Assert.True(structure.Grid.SetBlock(cell.X, cell.Y, cell.Z, new Block(oldId, 50)));

        Assert.True(structure.TryReplaceBlockTypes([cell], [], newId, out string message), message);

        Block replaced = structure.Grid.GetBlock(cell.X, cell.Y, cell.Z);
        Assert.Equal(newId, replaced.Id);
        Assert.Equal((ushort)100, replaced.Health);
        Assert.True(structure.TryGetLegacySpatialBlock(cell.X, cell.Y, cell.Z, out SpatialBlock replacedSpatial));
        Assert.Equal(beforeSpatial.Geometry.Orientation, replacedSpatial.Geometry.Orientation);
        Assert.True(structure.CanUndoBuilderEdit);

        Assert.True(structure.UndoBuilderEdit());
        Block restored = structure.Grid.GetBlock(cell.X, cell.Y, cell.Z);
        Assert.Equal(oldId, restored.Id);
        Assert.Equal((ushort)50, restored.Health);

        Assert.True(structure.RedoBuilderEdit());
        Block redone = structure.Grid.GetBlock(cell.X, cell.Y, cell.Z);
        Assert.Equal(newId, redone.Id);
        Assert.Equal((ushort)100, redone.Health);
    }

    [Fact]
    public void ReplacesFreeformSpatialBlockAndPreservesIdGeometryAndShapeOverride()
    {
        var structure = CreateStructure();
        Assert.True(structure.TryPlaceSpatialBlocks([
            MakePlacement(structure, Vector3.UnitX, BlockShapeKind.Box)
        ], out long[] ids));
        long instanceId = Assert.Single(ids);
        Assert.True(structure.TryGetSpatialBlock(instanceId, out SpatialBlock before));

        ushort newId = structure.Registry.Get("reinforced_hull").Id;
        Assert.True(structure.TryReplaceBlockTypes([], [instanceId], newId, out string message), message);

        Assert.True(structure.TryGetSpatialBlock(instanceId, out SpatialBlock replaced));
        Assert.Equal(newId, replaced.Block.Id);
        Assert.Equal(structure.Registry.Get("reinforced_hull").GetMaximumHealth(replaced.Geometry.Dimensions, replaced.ShapeOverride), replaced.Block.Health);
        Assert.Equal(before.InstanceId, replaced.InstanceId);
        Assert.Equal(before.Geometry, replaced.Geometry);
        Assert.Equal(BlockShapeKind.Box, replaced.ShapeOverride);
        Assert.True(structure.IsSpatialBlockConnected(instanceId));

        Assert.True(structure.UndoBuilderEdit());
        Assert.True(structure.TryGetSpatialBlock(instanceId, out SpatialBlock restored));
        Assert.Equal(before.Block, restored.Block);
        Assert.Equal(before.Geometry, restored.Geometry);

        Assert.True(structure.RedoBuilderEdit());
        Assert.True(structure.TryGetSpatialBlock(instanceId, out SpatialBlock redone));
        Assert.Equal(newId, redone.Block.Id);
        Assert.Equal(before.Geometry, redone.Geometry);
    }

    [Fact]
    public void ReplacesMixedLegacyAndSpatialSelectionAsOneUndoableTransaction()
    {
        var structure = CreateStructure();
        var legacyCell = (X: structure.Core.X + 1, Y: structure.Core.Y, Z: structure.Core.Z);
        Assert.True(structure.PlaceBlockAt(legacyCell.X, legacyCell.Y, legacyCell.Z, "hull"));
        Assert.True(structure.TryPlaceSpatialBlocks([
            MakePlacement(structure, Vector3.UnitY)
        ], out long[] spatialIds));
        long spatialId = Assert.Single(spatialIds);
        ushort newId = structure.Registry.Get("reinforced_hull").Id;

        Assert.True(structure.TryReplaceBlockTypes([legacyCell], [spatialId], newId, out string message), message);
        Assert.Equal(newId, structure.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).Id);
        Assert.True(structure.TryGetSpatialBlock(spatialId, out SpatialBlock replacedSpatial));
        Assert.Equal(newId, replacedSpatial.Block.Id);
        Assert.Equal(0, structure.Stats.DisconnectedCount);

        Assert.True(structure.UndoBuilderEdit());
        Assert.Equal(structure.Registry.Get("hull").Id, structure.Grid.GetBlock(
            legacyCell.X, legacyCell.Y, legacyCell.Z).Id);
        Assert.True(structure.TryGetSpatialBlock(spatialId, out SpatialBlock restoredSpatial));
        Assert.Equal(structure.Registry.Get("hull").Id, restoredSpatial.Block.Id);

        Assert.True(structure.RedoBuilderEdit());
        Assert.Equal(newId, structure.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).Id);
        Assert.True(structure.TryGetSpatialBlock(spatialId, out SpatialBlock redoneSpatial));
        Assert.Equal(newId, redoneSpatial.Block.Id);
    }

    [Fact]
    public void RejectsAdaptiveVoxelReplacementWithoutLosingDamageTree()
    {
        var structure = CreateStructure();
        var cell = (X: structure.Core.X + 1, Y: structure.Core.Y, Z: structure.Core.Z);
        ushort oldId = structure.Registry.Get("hull").Id;
        ushort newId = structure.Registry.Get("reinforced_hull").Id;
        Assert.True(structure.PlaceBlockAt(cell.X, cell.Y, cell.Z, "hull"));
        Assert.True(structure.TrySubdivideBlockAt(cell.X, cell.Y, cell.Z, new Vector3(0.5f)));
        Assert.True(structure.TryGetAdaptiveBlock(cell.X, cell.Y, cell.Z, out AdaptiveVoxelBlock beforeAdaptive));
        AdaptiveVoxelBlockSnapshot before = beforeAdaptive.CaptureSnapshot();
        Assert.NotNull(before.Root.Children);

        Block beforeBlock = structure.Grid.GetBlock(cell.X, cell.Y, cell.Z);
        Assert.False(structure.TryReplaceBlockTypes([cell], [], newId, out string message));
        Assert.Contains("adaptive-voxel", message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(beforeBlock, structure.Grid.GetBlock(cell.X, cell.Y, cell.Z));

        Assert.True(structure.TryGetAdaptiveBlock(cell.X, cell.Y, cell.Z, out AdaptiveVoxelBlock afterAdaptive));
        AdaptiveVoxelBlockSnapshot after = afterAdaptive.CaptureSnapshot();
        Assert.Equal(before.Root.SplitMask, after.Root.SplitMask);
        Assert.Equal(before.Root.Integrity, after.Root.Integrity);
        Assert.Equal(before.Root.Children?.Length, after.Root.Children?.Length);
        Assert.False(structure.CanUndoBuilderEdit);
    }

    [Fact]
    public void RejectsCoreAndUnknownReplacementWithoutChangingStructure()
    {
        var structure = CreateStructure();
        var cell = (X: structure.Core.X + 1, Y: structure.Core.Y, Z: structure.Core.Z);
        Assert.True(structure.PlaceBlockAt(cell.X, cell.Y, cell.Z, "hull"));
        Block before = structure.Grid.GetBlock(cell.X, cell.Y, cell.Z);

        Assert.False(structure.TryReplaceBlockTypes([structure.Core], [],
            structure.Registry.Get("reinforced_hull").Id, out _));
        Assert.False(structure.TryReplaceBlockTypes([cell], [],
            ushort.MaxValue, out _));

        Assert.Equal(before, structure.Grid.GetBlock(cell.X, cell.Y, cell.Z));
        Assert.Equal(0, structure.Stats.DisconnectedCount);
        Assert.False(structure.CanUndoBuilderEdit);
    }

    [Fact]
    public void RejectsDuplicateAndOversizedSelectionsWithoutMutation()
    {
        var structure = CreateStructure();
        var cell = (X: structure.Core.X + 1, Y: structure.Core.Y, Z: structure.Core.Z);
        Assert.True(structure.PlaceBlockAt(cell.X, cell.Y, cell.Z, "hull"));
        Block before = structure.Grid.GetBlock(cell.X, cell.Y, cell.Z);
        ushort replacementId = structure.Registry.Get("reinforced_hull").Id;

        Assert.False(structure.TryReplaceBlockTypes([cell, cell], [], replacementId, out _));
        var oversized = Enumerable.Repeat(cell, BlockStructure.MaximumBatchPlacementCount + 1).ToArray();
        Assert.False(structure.TryReplaceBlockTypes(oversized, [], replacementId, out _));

        Assert.Equal(before, structure.Grid.GetBlock(cell.X, cell.Y, cell.Z));
        Assert.False(structure.CanUndoBuilderEdit);
    }
}
