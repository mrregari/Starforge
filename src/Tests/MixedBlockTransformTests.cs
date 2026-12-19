using System.Numerics;
using Engine.Structures;
using GameShared.Content;
using Xunit;

namespace Starforge.Tests;

public sealed class MixedBlockTransformTests
{
    private static readonly (int X, int Y, int Z) LegacyCell = (9, 6, 15);

    private static BlockStructure CreateShip(out long[] spatialIds, bool addMoveObstacle = false)
    {
        BlockRegistry registry = ContentLoader.Load().Blocks;
        BlockStructure ship = StarterShipFactory.Create(registry);
        ushort hullId = registry.Get("block_hull").Id;

        var placements = new List<SpatialBlockPlacement>
        {
            new(
                hullId,
                new BlockInstanceGeometry(
                    new Vector3(-1f, 1f, 0f),
                    new BlockDimensions(Vector3.One),
                    Quaternion.Identity))
        };

        if (addMoveObstacle)
        {
            // Touches the selected OBB, remains connected through it, but occupies
            // the selected OBB's destination after a one-cell move along -X.
            placements.Add(new SpatialBlockPlacement(
                hullId,
                new BlockInstanceGeometry(
                    new Vector3(-2f, 1f, 0f),
                    new BlockDimensions(Vector3.One),
                    Quaternion.Identity)));
        }

        Assert.True(ship.TryPlaceSpatialBlocks(placements, out spatialIds));
        return ship;
    }

    [Fact]
    public void MixedMove_UpdatesGridAndObbInOneUndoableTransaction()
    {
        BlockStructure ship = CreateShip(out long[] spatialIds);
        long selectedSpatialId = Assert.Single(spatialIds);

        Assert.True(ship.CanMoveMixedBlocks(
            [LegacyCell], [selectedSpatialId], -1, 0, 0));
        Assert.True(ship.TryMoveMixedBlocks(
            [LegacyCell], [selectedSpatialId], -1, 0, 0));

        Assert.True(ship.Grid.GetBlock(9, 6, 15).IsAir);
        Assert.False(ship.Grid.GetBlock(8, 6, 15).IsAir);
        Assert.True(ship.TryGetLegacySpatialBlock(8, 6, 15, out SpatialBlock movedLegacy));
        Assert.Equal(new Vector3(-2f, 0f, 0f), movedLegacy.Geometry.Center);

        SpatialBlock movedSpatial = Assert.Single(ship.SpatialBlocks);
        Assert.Equal(selectedSpatialId, movedSpatial.InstanceId);
        Assert.Equal(new Vector3(-2f, 1f, 0f), movedSpatial.Geometry.Center);
        Assert.Equal(0, ship.Stats.DisconnectedCount);

        // A single Undo must restore both geometries, not just one half of the group.
        Assert.True(ship.UndoBuilderEdit());
        Assert.False(ship.Grid.GetBlock(9, 6, 15).IsAir);
        Assert.True(ship.Grid.GetBlock(8, 6, 15).IsAir);
        SpatialBlock restoredSpatial = Assert.Single(ship.SpatialBlocks);
        Assert.Equal(selectedSpatialId, restoredSpatial.InstanceId);
        Assert.Equal(new Vector3(-1f, 1f, 0f), restoredSpatial.Geometry.Center);
    }

    [Fact]
    public void MixedMove_RejectsObbCollisionAndRollsBackGridHalf()
    {
        BlockStructure ship = CreateShip(out long[] spatialIds, addMoveObstacle: true);
        long selectedSpatialId = spatialIds[0];

        // The legacy destination is valid by itself and the OBB movement is valid
        // by itself, but the moved OBB would overlap the stationary OBB. The mixed
        // validator must reject the final state without committing the grid move.
        Assert.False(ship.CanMoveMixedBlocks(
            [LegacyCell], [selectedSpatialId], -1, 0, 0));
        Assert.False(ship.TryMoveMixedBlocks(
            [LegacyCell], [selectedSpatialId], -1, 0, 0));

        Assert.False(ship.Grid.GetBlock(9, 6, 15).IsAir);
        Assert.True(ship.Grid.GetBlock(8, 6, 15).IsAir);
        Assert.Equal(
            new Vector3(-1f, 1f, 0f),
            ship.SpatialBlocks.Single(block => block.InstanceId == selectedSpatialId).Geometry.Center);
        Assert.Equal(2, ship.SpatialBlocks.Count);
        Assert.Equal(0, ship.Stats.DisconnectedCount);
    }

    [Fact]
    public void MixedRotation_UsesLegacyPivotAndRotatesObbAroundSameWorldPoint()
    {
        BlockStructure ship = CreateShip(out long[] spatialIds);
        long selectedSpatialId = Assert.Single(spatialIds);

        Assert.True(ship.CanRotateMixedBlocks(
            [LegacyCell], [selectedSpatialId], LegacyCell, BlockRotationAxis.Z, 1));
        Assert.True(ship.TryRotateMixedBlocks(
            [LegacyCell], [selectedSpatialId], LegacyCell, BlockRotationAxis.Z, 1));

        Assert.False(ship.Grid.GetBlock(9, 6, 15).IsAir);
        SpatialBlock rotated = Assert.Single(ship.SpatialBlocks);
        Assert.Equal(selectedSpatialId, rotated.InstanceId);
        Assert.Equal(new Vector3(-2f, 0f, 0f), rotated.Geometry.Center);
        Assert.Equal(0, ship.Stats.DisconnectedCount);

        Assert.True(ship.UndoBuilderEdit());
        SpatialBlock restored = Assert.Single(ship.SpatialBlocks);
        Assert.Equal(new Vector3(-1f, 1f, 0f), restored.Geometry.Center);
    }

    [Fact]
    public void MixedTransforms_RejectIncompleteOrDuplicateSelections()
    {
        BlockStructure ship = CreateShip(out long[] spatialIds);
        long selectedSpatialId = Assert.Single(spatialIds);

        Assert.False(ship.TryMoveMixedBlocks([LegacyCell], [], -1, 0, 0));
        Assert.False(ship.TryMoveMixedBlocks([LegacyCell, LegacyCell], [selectedSpatialId], -1, 0, 0));
        Assert.False(ship.TryMoveMixedBlocks([LegacyCell], [selectedSpatialId, selectedSpatialId], -1, 0, 0));
        Assert.False(ship.TryRotateMixedBlocks(
            [LegacyCell], [selectedSpatialId], (8, 6, 15), BlockRotationAxis.Z, 1));
    }
}
