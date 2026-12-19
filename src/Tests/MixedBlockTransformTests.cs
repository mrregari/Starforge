using System.Numerics;
using Engine.Prototypes;
using Engine.Structures;
using GameShared.Content;
using GameShared.Systems;
using Xunit;

namespace Starforge.Tests;

public sealed class MixedBlockTransformTests
{
    private static readonly (int X, int Y, int Z) LegacyCell = (1, 2, 2);

    private static BlockStructure CreateStructure(out long selectedSpatialId, bool addMoveObstacle = false)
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
                  canResize: "true"
            """);

        BlockRegistry registry = BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());
        var structure = new BlockStructure("mixed-transform-test", 5, 5, 5, registry);
        ushort hullId = registry.Get("hull").Id;

        // Core (2,2,2) -> support (2,3,2) -> moved legacy cell (1,2,2).
        Assert.True(structure.TryPlaceBlocks(
        [
            (1, 2, 2, hullId),
            (2, 3, 2, hullId)
        ]));

        var placements = new List<SpatialBlockPlacement>
        {
            new(
                hullId,
                new BlockInstanceGeometry(
                    new Vector3(-1f, 0f, 1f),
                    new BlockDimensions(Vector3.One),
                    Quaternion.Identity))
        };

        if (addMoveObstacle)
        {
            // The blocker touches the selected OBB, so it remains connected. It is
            // exactly where that selected OBB would land after the shared +Y move.
            placements.Add(new SpatialBlockPlacement(
                hullId,
                new BlockInstanceGeometry(
                    new Vector3(-1f, 1f, 1f),
                    new BlockDimensions(Vector3.One),
                    Quaternion.Identity)));
        }

        Assert.True(structure.TryPlaceSpatialBlocks(placements, out long[] ids));
        selectedSpatialId = ids[0];
        return structure;
    }

    [Fact]
    public void MixedMove_UpdatesGridAndObbInOneUndoableTransaction()
    {
        BlockStructure structure = CreateStructure(out long spatialId);

        Assert.True(structure.CanMoveMixedBlocks([LegacyCell], [spatialId], 0, 1, 0));
        Assert.True(structure.TryMoveMixedBlocks([LegacyCell], [spatialId], 0, 1, 0));

        Assert.True(structure.Grid.GetBlock(1, 2, 2).IsAir);
        Assert.False(structure.Grid.GetBlock(1, 3, 2).IsAir);
        Assert.True(structure.TryGetLegacySpatialBlock(1, 3, 2, out SpatialBlock movedLegacy));
        Assert.Equal(new Vector3(-1f, 1f, 0f), movedLegacy.Geometry.Center);

        SpatialBlock movedSpatial = Assert.Single(
            structure.SpatialBlocks, block => block.InstanceId == spatialId);
        Assert.Equal(new Vector3(-1f, 1f, 1f), movedSpatial.Geometry.Center);
        Assert.Equal(0, structure.Stats.DisconnectedCount);

        // A single Undo must restore both geometries, not just one half of the group.
        Assert.True(structure.UndoBuilderEdit());
        Assert.False(structure.Grid.GetBlock(1, 2, 2).IsAir);
        Assert.True(structure.Grid.GetBlock(1, 3, 2).IsAir);
        SpatialBlock restored = Assert.Single(
            structure.SpatialBlocks, block => block.InstanceId == spatialId);
        Assert.Equal(new Vector3(-1f, 0f, 1f), restored.Geometry.Center);
    }

    [Fact]
    public void MixedMove_RejectsObbCollisionAndRollsBackGridHalf()
    {
        BlockStructure structure = CreateStructure(out long spatialId, addMoveObstacle: true);

        Assert.False(structure.CanMoveMixedBlocks([LegacyCell], [spatialId], 0, 1, 0));
        Assert.False(structure.TryMoveMixedBlocks([LegacyCell], [spatialId], 0, 1, 0));

        Assert.False(structure.Grid.GetBlock(1, 2, 2).IsAir);
        Assert.True(structure.Grid.GetBlock(1, 3, 2).IsAir);
        Assert.Equal(
            new Vector3(-1f, 0f, 1f),
            structure.SpatialBlocks.Single(block => block.InstanceId == spatialId).Geometry.Center);
        Assert.Equal(2, structure.SpatialBlocks.Count);
        Assert.Equal(0, structure.Stats.DisconnectedCount);
    }

    [Fact]
    public void MixedRotation_UsesLegacyPivotAndRotatesObbAroundSameLocalPoint()
    {
        BlockStructure structure = CreateStructure(out long spatialId);

        Assert.True(structure.CanRotateMixedBlocks(
            [LegacyCell], [spatialId], LegacyCell, BlockRotationAxis.X, 1));
        Assert.True(structure.TryRotateMixedBlocks(
            [LegacyCell], [spatialId], LegacyCell, BlockRotationAxis.X, 1));

        Assert.False(structure.Grid.GetBlock(1, 2, 2).IsAir);
        SpatialBlock rotated = Assert.Single(
            structure.SpatialBlocks, block => block.InstanceId == spatialId);
        Assert.Equal(new Vector3(-1f, -1f, 0f), rotated.Geometry.Center);
        Assert.Equal(0, structure.Stats.DisconnectedCount);

        Assert.True(structure.UndoBuilderEdit());
        SpatialBlock restored = Assert.Single(
            structure.SpatialBlocks, block => block.InstanceId == spatialId);
        Assert.Equal(new Vector3(-1f, 0f, 1f), restored.Geometry.Center);
    }

    [Fact]
    public void MixedTransforms_RejectIncompleteOrDuplicateSelections()
    {
        BlockStructure structure = CreateStructure(out long spatialId);

        Assert.False(structure.TryMoveMixedBlocks([LegacyCell], [], 0, 1, 0));
        Assert.False(structure.TryMoveMixedBlocks([LegacyCell, LegacyCell], [spatialId], 0, 1, 0));
        Assert.False(structure.TryMoveMixedBlocks([LegacyCell], [spatialId, spatialId], 0, 1, 0));
        Assert.False(structure.TryRotateMixedBlocks(
            [LegacyCell], [spatialId], (0, 2, 2), BlockRotationAxis.X, 1));
    }
}
