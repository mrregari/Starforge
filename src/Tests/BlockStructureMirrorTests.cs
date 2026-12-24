using System.Numerics;
using Engine.Prototypes;
using Engine.Structures;
using Engine.World;
using GameShared.Content;
using GameShared.Systems;
using Xunit;

namespace Starforge.Tests;

public sealed class BlockStructureMirrorTests
{
    private static BlockRegistry CreateRegistry(bool includeWedge = false)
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
        if (includeWedge)
        {
            prototypes.LoadYaml("""
                id: wedge_hull
                name: Wedge Hull
                components:
                  - type: shipBlock
                    properties:
                      mass: "2"
                      maxHealth: "100"
                      shape: "wedge"
                """);
        }

        return BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());
    }

    private static BlockStructure CreateStructure() =>
        new("mirror-test", 5, 5, 5, CreateRegistry());

    private static SpatialBlockPlacement MakePlacement(BlockStructure structure, Vector3 center) =>
        new(
            structure.Registry.Get("hull").Id,
            new BlockInstanceGeometry(center, BlockDimensions.Unit, Quaternion.Identity));

    [Fact]
    public void MirrorsMixedLegacyAndSpatialSelectionAsOneUndoRedoTransaction()
    {
        var structure = CreateStructure();
        var legacyCell = (X: structure.Core.X + 1, Y: structure.Core.Y, Z: structure.Core.Z);
        Assert.True(structure.PlaceBlockAt(legacyCell.X, legacyCell.Y, legacyCell.Z, "hull"));
        Assert.True(structure.TryGetLegacySpatialBlock(
            legacyCell.X, legacyCell.Y, legacyCell.Z, out SpatialBlock legacyBefore));

        Assert.True(structure.TryPlaceSpatialBlocks([
            MakePlacement(structure, Vector3.UnitY),
            MakePlacement(structure, new Vector3(1f, 1f, 0f))
        ], out long[] spatialIds));
        Assert.Equal(2, spatialIds.Length);
        long supportId = spatialIds[0];
        long selectedSpatialId = spatialIds[1];

        Assert.True(structure.TryMirrorBlocks(
            [legacyCell], [selectedSpatialId],
            BlockRotationAxis.X, 0f, out string message), message);

        Assert.True(structure.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.False(structure.IsLegacySpatialBlock(legacyBefore.InstanceId));
        Assert.True(structure.TryGetSpatialBlock(legacyBefore.InstanceId, out SpatialBlock mirroredLegacy));
        Assert.Equal(new Vector3(-1f, 0f, 0f), mirroredLegacy.Geometry.Center);

        Assert.True(structure.TryGetSpatialBlock(selectedSpatialId, out SpatialBlock mirroredSpatial));
        Assert.Equal(new Vector3(-1f, 1f, 0f), mirroredSpatial.Geometry.Center);
        Assert.True(structure.TryGetSpatialBlock(supportId, out SpatialBlock unchangedSupport));
        Assert.Equal(Vector3.UnitY, unchangedSupport.Geometry.Center);
        Assert.Equal(0, structure.Stats.DisconnectedCount);

        Assert.True(structure.UndoBuilderEdit());
        Assert.False(structure.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.True(structure.TryGetLegacySpatialBlock(
            legacyCell.X, legacyCell.Y, legacyCell.Z, out SpatialBlock restoredLegacy));
        Assert.Equal(legacyBefore.InstanceId, restoredLegacy.InstanceId);
        Assert.True(structure.IsLegacySpatialBlock(restoredLegacy.InstanceId));
        Assert.True(structure.TryGetSpatialBlock(selectedSpatialId, out SpatialBlock restoredSpatial));
        Assert.Equal(new Vector3(1f, 1f, 0f), restoredSpatial.Geometry.Center);
        Assert.Equal(0, structure.Stats.DisconnectedCount);

        Assert.True(structure.RedoBuilderEdit());
        Assert.True(structure.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.False(structure.IsLegacySpatialBlock(legacyBefore.InstanceId));
        Assert.True(structure.TryGetSpatialBlock(legacyBefore.InstanceId, out mirroredLegacy));
        Assert.Equal(new Vector3(-1f, 0f, 0f), mirroredLegacy.Geometry.Center);
        Assert.True(structure.TryGetSpatialBlock(selectedSpatialId, out mirroredSpatial));
        Assert.Equal(new Vector3(-1f, 1f, 0f), mirroredSpatial.Geometry.Center);
        Assert.Equal(0, structure.Stats.DisconnectedCount);
    }

    [Fact]
    public void MirrorsLegacySupportAndOversizedSpatialChildAsOneConnectedChain()
    {
        var structure = new BlockStructure("large-mirror-test", 9, 9, 9, CreateRegistry());
        var legacyCell = (X: structure.Core.X + 1, Y: structure.Core.Y, Z: structure.Core.Z);
        Assert.True(structure.PlaceBlockAt(legacyCell.X, legacyCell.Y, legacyCell.Z, "hull"));

        SpatialBlockPlacement placement = new(
            structure.Registry.Get("hull").Id,
            new BlockInstanceGeometry(
                new Vector3(2f, 0f, 0f),
                new BlockDimensions(new Vector3(1f, 2f, 0.25f)),
                Quaternion.Identity));
        Assert.True(structure.TryPlaceSpatialBlocks([placement], out long[] ids));
        long spatialId = Assert.Single(ids);
        Assert.True(structure.TryResizeSpatialBlock(
            spatialId,
            new BlockDimensions(new Vector3(2f, 2f, 0.25f)),
            SpatialBlockFace.PositiveX));
        Assert.True(structure.TryGetSpatialBlock(spatialId, out SpatialBlock resized));
        Assert.Equal(2.5f, resized.Geometry.Center.X, 4);

        Assert.True(structure.TryMirrorBlocks(
            [legacyCell], [spatialId], BlockRotationAxis.X, 0f, out string message), message);

        Assert.True(structure.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.True(structure.TryGetSpatialBlock(spatialId, out SpatialBlock mirroredChild));
        Assert.Equal(-2.5f, mirroredChild.Geometry.Center.X, 4);
        Assert.True(structure.IsSpatialBlockConnected(spatialId));
        Assert.Equal(0, structure.Stats.DisconnectedCount);
        Assert.Equal(3, structure.Stats.BlockCount);

        Assert.True(structure.UndoBuilderEdit());
        Assert.False(structure.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.True(structure.TryGetSpatialBlock(spatialId, out SpatialBlock restoredChild));
        Assert.Equal(2.5f, restoredChild.Geometry.Center.X, 4);
        Assert.Equal(0, structure.Stats.DisconnectedCount);
    }

    [Fact]
    public void MirrorsLegacyBlockAcrossArbitraryShipLocalPlaneAndSupportsUndoRedo()
    {
        var structure = CreateStructure();
        var cell = (X: structure.Core.X + 1, Y: structure.Core.Y, Z: structure.Core.Z);
        Assert.True(structure.PlaceBlockAt(cell.X, cell.Y, cell.Z, "hull"));
        Assert.True(structure.TryGetLegacySpatialBlock(cell.X, cell.Y, cell.Z, out SpatialBlock before));

        Assert.True(structure.TryMirrorBlocks(
            [cell], [], new Vector3(1f, 1f, 0f), 0f, out string message), message);

        Assert.True(structure.Grid.GetBlock(cell.X, cell.Y, cell.Z).IsAir);
        Assert.True(structure.TryGetSpatialBlock(before.InstanceId, out SpatialBlock mirrored));
        Assert.InRange(Vector3.Distance(mirrored.Geometry.Center, new Vector3(0f, -1f, 0f)), 0f, 1e-4f);
        Assert.True(structure.IsSpatialBlockConnected(before.InstanceId));
        Assert.Equal(0, structure.Stats.DisconnectedCount);

        Assert.True(structure.UndoBuilderEdit());
        Assert.True(structure.TryGetLegacySpatialBlock(cell.X, cell.Y, cell.Z, out SpatialBlock restored));
        Assert.Equal(before.InstanceId, restored.InstanceId);
        Assert.Equal(0, structure.Stats.DisconnectedCount);

        Assert.True(structure.RedoBuilderEdit());
        Assert.True(structure.TryGetSpatialBlock(before.InstanceId, out mirrored));
        Assert.InRange(Vector3.Distance(mirrored.Geometry.Center, new Vector3(0f, -1f, 0f)), 0f, 1e-4f);
        Assert.Equal(0, structure.Stats.DisconnectedCount);
    }

    [Fact]
    public void MirroredLegacyWedgeBecomesExplicitMirroredSpatialShape()
    {
        BlockRegistry registry = CreateRegistry(includeWedge: true);
        var structure = new BlockStructure("wedge-mirror-test", 5, 5, 5, registry);
        var cell = (X: structure.Core.X + 1, Y: structure.Core.Y, Z: structure.Core.Z);
        Assert.True(structure.PlaceBlockAt(cell.X, cell.Y, cell.Z, "wedge_hull"));
        Assert.True(structure.TryGetLegacySpatialBlock(cell.X, cell.Y, cell.Z, out SpatialBlock before));

        Assert.True(structure.TryMirrorBlocks(
            [cell], [], BlockRotationAxis.X, 0f, out string message), message);

        Assert.True(structure.Grid.GetBlock(cell.X, cell.Y, cell.Z).IsAir);
        Assert.False(structure.IsLegacySpatialBlock(before.InstanceId));
        Assert.True(structure.TryGetSpatialBlock(before.InstanceId, out SpatialBlock mirrored));
        Assert.Equal(BlockShapeKind.MirroredWedge, mirrored.ShapeOverride);
        Assert.Equal(new Vector3(-1f, 0f, 0f), mirrored.Geometry.Center);
        Assert.Equal(before.Block.Health, mirrored.Block.Health);
        Assert.Equal(0, structure.Stats.DisconnectedCount);

        Assert.True(structure.UndoBuilderEdit());
        Assert.True(structure.TryGetLegacySpatialBlock(cell.X, cell.Y, cell.Z, out SpatialBlock restored));
        Assert.Equal(before.InstanceId, restored.InstanceId);
        Assert.Null(restored.ShapeOverride);
        Assert.True(structure.IsLegacySpatialBlock(restored.InstanceId));
    }

    [Fact]
    public void RejectedMirrorThatOverlapsCoreLeavesMixedSelectionUntouched()
    {
        var structure = CreateStructure();
        var legacyCell = (X: structure.Core.X + 1, Y: structure.Core.Y, Z: structure.Core.Z);
        Assert.True(structure.PlaceBlockAt(legacyCell.X, legacyCell.Y, legacyCell.Z, "hull"));
        Assert.True(structure.TryGetLegacySpatialBlock(
            legacyCell.X, legacyCell.Y, legacyCell.Z, out SpatialBlock legacyBefore));
        Assert.True(structure.TryPlaceSpatialBlocks([
            MakePlacement(structure, Vector3.UnitY),
            MakePlacement(structure, new Vector3(1f, 1f, 0f))
        ], out long[] ids));
        Assert.True(structure.TryGetSpatialBlock(ids[1], out SpatialBlock spatialBefore));

        Assert.False(structure.TryMirrorBlocks(
            [legacyCell], [ids[1]], BlockRotationAxis.X, 0.5f, out _));

        Assert.False(structure.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.True(structure.TryGetLegacySpatialBlock(
            legacyCell.X, legacyCell.Y, legacyCell.Z, out SpatialBlock legacyAfter));
        Assert.Equal(legacyBefore, legacyAfter);
        Assert.True(structure.TryGetSpatialBlock(ids[1], out SpatialBlock spatialAfter));
        Assert.Equal(spatialBefore, spatialAfter);
        Assert.False(structure.CanUndoBuilderEdit);
        Assert.Equal(0, structure.Stats.DisconnectedCount);
    }

    [Theory]
    [InlineData(BlockRotationAxis.X)]
    [InlineData(BlockRotationAxis.Y)]
    [InlineData(BlockRotationAxis.Z)]
    public void MirrorOnSymmetryPlaneIsANoOpWithoutAddingHistory(BlockRotationAxis axis)
    {
        var structure = CreateStructure();
        var cell = axis switch
        {
            BlockRotationAxis.X => (X: structure.Core.X + 1, Y: structure.Core.Y, Z: structure.Core.Z),
            BlockRotationAxis.Y => (X: structure.Core.X, Y: structure.Core.Y + 1, Z: structure.Core.Z),
            BlockRotationAxis.Z => (X: structure.Core.X, Y: structure.Core.Y, Z: structure.Core.Z + 1),
            _ => throw new ArgumentOutOfRangeException(nameof(axis))
        };
        Assert.True(structure.PlaceBlockAt(cell.X, cell.Y, cell.Z, "hull"));

        Assert.False(structure.TryMirrorBlocks([cell], [], axis, 1f, out _));

        Assert.False(structure.Grid.GetBlock(cell.X, cell.Y, cell.Z).IsAir);
        Assert.True(structure.TryGetLegacySpatialBlock(
            cell.X, cell.Y, cell.Z, out SpatialBlock unchanged));
        Assert.True(structure.IsLegacySpatialBlock(unchanged.InstanceId));
        Assert.Null(unchanged.ShapeOverride);
        Assert.False(structure.CanUndoBuilderEdit);
    }

    [Fact]
    public void MirrorRejectsInvalidAxisAndNonFinitePlane()
    {
        var structure = CreateStructure();
        var cell = (X: structure.Core.X + 1, Y: structure.Core.Y, Z: structure.Core.Z);
        Assert.True(structure.PlaceBlockAt(cell.X, cell.Y, cell.Z, "hull"));
        Block before = structure.Grid.GetBlock(cell.X, cell.Y, cell.Z);

        Assert.False(structure.TryMirrorBlocks([cell], [], (BlockRotationAxis)99, 0f, out _));
        Assert.False(structure.TryMirrorBlocks([cell], [], BlockRotationAxis.X, float.NaN, out _));

        Assert.Equal(before, structure.Grid.GetBlock(cell.X, cell.Y, cell.Z));
        Assert.False(structure.CanUndoBuilderEdit);
    }
}
