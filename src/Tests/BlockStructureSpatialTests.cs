using System.Numerics;
using Engine.Prototypes;
using Engine.Parameters;
using Engine.Structures;
using Engine.World;
using GameShared.Content;
using GameShared.Systems;
using Starforge.Server.World;
using Xunit;

namespace Starforge.Tests;

public sealed class BlockStructureSpatialTests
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
            id: fixed_hull
            name: Fixed Hull
            components:
              - type: shipBlock
                properties:
                  mass: "2"
                  maxHealth: "100"
                  canResize: "false"
            """);
        return BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());
    }

    private static BlockStructure CreateStructure() =>
        new("spatial-test", 5, 5, 5, CreateRegistry());

    private static SpatialBlockPlacement MakePlacement(BlockStructure structure, Vector3 center, Vector3? size = null)
    {
        return new SpatialBlockPlacement(
            structure.Registry.Get("hull").Id,
            new BlockInstanceGeometry(
                center,
                new BlockDimensions(size ?? Vector3.One),
                Quaternion.Identity));
    }

    [Fact]
    public void LegacySpatialInstanceMapsBackToItsGridCell()
    {
        var structure = CreateStructure();
        var cell = (X: structure.Core.X + 1, Y: structure.Core.Y, Z: structure.Core.Z);
        Assert.True(structure.PlaceBlockAt(cell.X, cell.Y, cell.Z, "hull"));
        Assert.True(structure.TryGetLegacySpatialBlock(cell.X, cell.Y, cell.Z, out SpatialBlock legacy));

        Assert.True(structure.TryGetLegacyCell(legacy.InstanceId, out var resolved));
        Assert.Equal(cell, resolved);
    }

    [Fact]
    public void MixedRemovalUsesGridCoordinatesAndFreeformIdsInOneTransaction()
    {
        var structure = CreateStructure();
        var legacyCell = (X: structure.Core.X + 1, Y: structure.Core.Y, Z: structure.Core.Z);
        Assert.True(structure.PlaceBlockAt(legacyCell.X, legacyCell.Y, legacyCell.Z, "hull"));
        Assert.True(structure.TryPlaceSpatialBlocks(
            [MakePlacement(structure, Vector3.UnitY)], out long[] placedIds));
        long freeformId = Assert.Single(placedIds);

        int removed = structure.RemoveMixedBlocks([legacyCell], [freeformId]);

        Assert.Equal(2, removed);
        Assert.True(structure.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.False(structure.TryGetSpatialBlock(freeformId, out _));
        Assert.Equal(1, structure.SpatialBlockCount);
        Assert.Equal(0, structure.Stats.DisconnectedCount);
    }

    [Fact]
    public void MixedRemovalHistoryUndoRedoRestoresLegacyAndSpatialBlocksAtomically()
    {
        var structure = CreateStructure();
        var legacyCell = (X: structure.Core.X + 1, Y: structure.Core.Y, Z: structure.Core.Z);
        Assert.True(structure.PlaceBlockAt(legacyCell.X, legacyCell.Y, legacyCell.Z, "hull"));
        Assert.True(structure.TryGetLegacySpatialBlock(
            legacyCell.X, legacyCell.Y, legacyCell.Z, out SpatialBlock legacyBefore));
        Assert.True(structure.TryPlaceSpatialBlocks(
            [MakePlacement(structure, Vector3.UnitY)], out long[] placedIds));
        long freeformId = Assert.Single(placedIds);

        Assert.True(structure.TryExecuteBuilderEdit(
            () => structure.RemoveMixedBlocks([legacyCell], [freeformId]) == 2));
        Assert.True(structure.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.False(structure.TryGetSpatialBlock(freeformId, out _));
        Assert.True(structure.CanUndoBuilderEdit);

        Assert.True(structure.UndoBuilderEdit());
        Assert.False(structure.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.True(structure.TryGetLegacySpatialBlock(
            legacyCell.X, legacyCell.Y, legacyCell.Z, out SpatialBlock restoredLegacy));
        Assert.Equal(legacyBefore.InstanceId, restoredLegacy.InstanceId);
        Assert.True(structure.TryGetSpatialBlock(freeformId, out SpatialBlock restoredFreeform));
        Assert.True(structure.IsSpatialBlockConnected(restoredFreeform.InstanceId));
        Assert.Equal(3, structure.Stats.BlockCount);
        Assert.True(structure.CanRedoBuilderEdit);

        Assert.True(structure.RedoBuilderEdit());
        Assert.True(structure.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.False(structure.TryGetSpatialBlock(freeformId, out _));
        Assert.Equal(1, structure.Stats.BlockCount);
        Assert.False(structure.CanRedoBuilderEdit);
    }

    [Fact]
    public void FreeformInstanceParametersSurviveUndoRedoAndVersionedSnapshots()
    {
        var structure = CreateStructure();
        Assert.True(structure.TryPlaceSpatialBlocks(
            [MakePlacement(structure, Vector3.UnitX)], out long[] placedIds));
        long instanceId = Assert.Single(placedIds);

        Assert.True(structure.TryExecuteBuilderEdit(() => structure.SetSpatialBlockParameter(
            instanceId, "shipWeapon.group.override", ParameterValue.Number(7))));
        Assert.True(structure.TryGetSpatialBlockParameter(instanceId, "shipWeapon.group.override", out ParameterValue assigned));
        Assert.Equal(7d, assigned.AsNumber());

        Assert.True(structure.UndoBuilderEdit());
        Assert.False(structure.TryGetSpatialBlockParameter(instanceId, "shipWeapon.group.override", out _));

        Assert.True(structure.RedoBuilderEdit());
        Assert.True(structure.TryGetSpatialBlockParameter(instanceId, "shipWeapon.group.override", out ParameterValue redone));
        Assert.Equal(7d, redone.AsNumber());

        ShipStructureSnapshot snapshot = SectorSnapshotService.CaptureBuilderRoom(structure);
        Assert.Equal(SectorSnapshotService.FourteenthVersion, SectorSnapshotService.CurrentVersion);
        BlockStructure restored = SectorSnapshotService.RestoreBuilderRoom(snapshot, structure.Registry, "restored");
        Assert.True(restored.TryGetSpatialBlockParameter(instanceId, "shipWeapon.group.override", out ParameterValue persisted));
        Assert.Equal(7d, persisted.AsNumber());
    }

    [Fact]
    public void RejectedBuilderTransactionRollsBackPartialMutation()
    {
        var structure = CreateStructure();
        SpatialBlockPlacement placement = MakePlacement(structure, new Vector3(1f, 0f, 0f));

        bool accepted = structure.TryExecuteBuilderEdit(() =>
        {
            Assert.True(structure.TryPlaceSpatialBlocks([placement], out _));
            return false;
        });

        Assert.False(accepted);
        Assert.Equal(1, structure.SpatialBlockCount);
        Assert.False(structure.CanUndoBuilderEdit);
        Assert.False(structure.CanRedoBuilderEdit);
    }

    [Fact]
    public void BuilderHistoryUndoRedoRestoresSpatialGroupGeometry()
    {
        var structure = CreateStructure();
        SpatialBlockPlacement[] placements =
        [
            MakePlacement(structure, new Vector3(1f, 0f, 0f)),
            MakePlacement(structure, new Vector3(2f, 0f, 0f)),
        ];

        Assert.True(structure.TryExecuteBuilderEdit(
            () => structure.TryPlaceSpatialBlocks(placements, out _)));
        long[] ids = structure.SpatialBlocks
            .Where(block => !structure.IsLegacySpatialBlock(block.InstanceId))
            .Select(block => block.InstanceId)
            .Order()
            .ToArray();
        Assert.Equal(2, ids.Length);
        Assert.True(structure.TryExecuteBuilderEdit(
            () => structure.TryMoveSpatialBlocks(ids, new Vector3(0f, 0.5f, 0f))));
        Assert.Equal(new Vector3(1f, 0.5f, 0f),
            Assert.Single(structure.SpatialBlocks, block => block.InstanceId == ids[0]).Geometry.Center);

        Assert.True(structure.UndoBuilderEdit());
        Assert.Equal(new Vector3(1f, 0f, 0f),
            Assert.Single(structure.SpatialBlocks, block => block.InstanceId == ids[0]).Geometry.Center);
        Assert.True(structure.CanRedoBuilderEdit);

        Assert.True(structure.RedoBuilderEdit());
        Assert.Equal(new Vector3(1f, 0.5f, 0f),
            Assert.Single(structure.SpatialBlocks, block => block.InstanceId == ids[0]).Geometry.Center);
        Assert.False(structure.CanRedoBuilderEdit);
    }

    [Fact]
    public void BuilderHistoryPreservesAdaptiveDamageAndBlockParameters()
    {
        var structure = CreateStructure();
        int x = structure.Core.X + 1;
        int y = structure.Core.Y;
        int z = structure.Core.Z;
        Assert.True(structure.PlaceBlockAt(x, y, z, "hull"));
        Assert.True(structure.SetBlockParameter(x, y, z, "Owner", Engine.Parameters.ParameterValue.Text("builder")));
        Assert.True(structure.TrySubdivideBlockAt(x, y, z, new Vector3(0.25f, 0.25f, 0.25f)));
        Assert.True(structure.TryGetAdaptiveBlock(x, y, z, out var beforeAdaptive));
        int leavesBefore = beforeAdaptive.LeafCount;

        Assert.True(structure.TryExecuteBuilderEdit(() =>
            structure.TryPlaceBlocks([(x + 1, y, z, structure.Registry.Get("hull").Id)])));
        Assert.False(structure.Grid.GetBlock(x + 1, y, z).IsAir);

        Assert.True(structure.UndoBuilderEdit());
        Assert.True(structure.Grid.GetBlock(x + 1, y, z).IsAir);
        Assert.True(structure.TryGetAdaptiveBlock(x, y, z, out var restoredAdaptive));
        Assert.Equal(leavesBefore, restoredAdaptive.LeafCount);
        Assert.True(structure.TryGetBlockParameters(x, y, z, out var parameters));
        Assert.Equal("builder", parameters.Get("Owner").AsText());

        Assert.True(structure.RedoBuilderEdit());
        Assert.False(structure.Grid.GetBlock(x + 1, y, z).IsAir);
        Assert.True(structure.TryGetAdaptiveBlock(x, y, z, out var redoneAdaptive));
        Assert.Equal(leavesBefore, redoneAdaptive.LeafCount);
        Assert.Equal(1, structure.SubdivisionBudget.Consumed);

        Assert.True(structure.TryExecuteBuilderEdit(() =>
        {
            int removed = structure.RemoveBlocks([(x, y, z)], notifyDestroyed: false);
            BlockConnectivitySystem.DestroyDisconnected(structure);
            return removed == 1;
        }));
        Assert.True(structure.Grid.GetBlock(x, y, z).IsAir);
        Assert.Equal(1, structure.SubdivisionBudget.Consumed);

        Assert.True(structure.UndoBuilderEdit());
        Assert.False(structure.Grid.GetBlock(x, y, z).IsAir);
        Assert.True(structure.TryGetAdaptiveBlock(x, y, z, out var restoredAfterRemoval));
        Assert.Equal(leavesBefore, restoredAfterRemoval.LeafCount);
        Assert.Equal(1, structure.SubdivisionBudget.Consumed);

        Assert.True(structure.RedoBuilderEdit());
        Assert.True(structure.Grid.GetBlock(x, y, z).IsAir);
        Assert.True(structure.Grid.GetBlock(x + 1, y, z).IsAir);
        Assert.Equal(1, structure.SubdivisionBudget.Consumed);
    }

    [Fact]
    public void LegacyGridBlocksAreMirroredIntoSpatialWorldAndUseFaceConnectivity()
    {
        var structure = CreateStructure();

        Assert.Equal(1, structure.SpatialBlockCount);
        Assert.True(structure.TryGetSpatialBlock(structure.CoreSpatialInstanceId, out SpatialBlock core));
        Assert.Equal(Vector3.Zero, core.Geometry.Center);
        Assert.True(structure.PlaceBlockAt(structure.Core.X + 1, structure.Core.Y, structure.Core.Z, "hull"));

        Assert.Equal(2, structure.SpatialBlockCount);
        Assert.True(structure.IsConnected(structure.Core.X + 1, structure.Core.Y, structure.Core.Z));
        Assert.Equal(12f, structure.Stats.TotalMass);
        Assert.Equal(200, structure.Stats.MaxHealth);
    }

    [Fact]
    public void StructureAnalysisReportsLegacyBoundsVolumeCenterAndInertia()
    {
        var structure = CreateStructure();
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X + 1, structure.Core.Y, structure.Core.Z, "hull"));

        StructureStats stats = structure.Stats;
        Assert.Equal(12f, stats.TotalMass, 5);
        Assert.Equal(2f, stats.TotalVolume, 5);
        Assert.Equal(new Vector3(1f / 6f, 0f, 0f), stats.CenterOfMass);
        Assert.Equal(new Vector3(-0.5f), stats.BoundsMin);
        Assert.Equal(new Vector3(1.5f, 0.5f, 0.5f), stats.BoundsMax);
        Assert.Equal(new Vector3(2f, 1f, 1f), stats.BoundsSize);
        Assert.Equal(2d, stats.InertiaTensor.Ixx, 5);
        Assert.Equal(11d / 3d, stats.InertiaTensor.Iyy, 5);
        Assert.Equal(11d / 3d, stats.InertiaTensor.Izz, 5);
        Assert.Equal(0d, stats.InertiaTensor.Ixy, 5);
        Assert.Equal(0d, stats.InertiaTensor.Ixz, 5);
        Assert.Equal(0d, stats.InertiaTensor.Iyz, 5);
        Assert.Equal(1f, stats.HullIntegrityRatio, 5);
    }

    [Fact]
    public void StructureAnalysisIncludesRotatedObbBoundsAndProductsOfInertia()
    {
        var structure = CreateStructure();
        Quaternion orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 4f);
        var placement = new SpatialBlockPlacement(
            structure.Registry.Get("hull").Id,
            new BlockInstanceGeometry(
                Vector3.UnitX,
                new BlockDimensions(new Vector3(1f, 2f, 0.25f)),
                orientation));

        Assert.True(structure.TryPlaceSpatialBlocks([placement], out _));
        StructureStats stats = structure.Stats;
        float expectedExtent = MathF.Cos(MathF.PI / 4f)
            + MathF.Sin(MathF.PI / 4f) * 0.125f;

        Assert.Equal(11f, stats.TotalMass, 5);
        Assert.Equal(1.5f, stats.TotalVolume, 5);
        Assert.Equal(new Vector3(1f / 11f, 0f, 0f), stats.CenterOfMass);
        Assert.Equal(2f, stats.BoundsSize.X, 5);
        Assert.Equal(expectedExtent * 2f, stats.BoundsSize.Y, 5);
        Assert.Equal(expectedExtent * 2f, stats.BoundsSize.Z, 5);
        Assert.True(stats.InertiaTensor.Ixx > 0d);
        Assert.True(stats.InertiaTensor.Iyy > 0d);
        Assert.True(stats.InertiaTensor.Izz > 0d);
        Assert.True(stats.InertiaTensor.Iyz < 0d);
    }

    [Fact]
    public void VariableBlockCanTouchCoreFaceAndScalesMassAndHealthByVolume()
    {
        var structure = CreateStructure();
        var placement = MakePlacement(structure, new Vector3(1f, 0f, 0f), new Vector3(1f, 2f, 0.25f));

        Assert.True(structure.CanPlaceSpatialBlocks([placement]));
        Assert.True(structure.TryPlaceSpatialBlocks([placement], out long[] ids));
        Assert.Single(ids);
        Assert.True(structure.IsSpatialBlockConnected(ids[0]));
        Assert.Equal(2, structure.Stats.BlockCount);
        Assert.Equal(11f, structure.Stats.TotalMass, 5);
        Assert.Equal(150, structure.Stats.MaxHealth);
        Assert.Equal(150, structure.Stats.TotalHealth);
    }

    [Fact]
    public void VariableBlockRejectsOverlapGapAndEdgeOnlyContact()
    {
        var structure = CreateStructure();

        Assert.False(structure.CanPlaceSpatialBlocks([
            MakePlacement(structure, new Vector3(0.75f, 0f, 0f), new Vector3(1f, 2f, 0.25f))]));
        Assert.False(structure.CanPlaceSpatialBlocks([
            MakePlacement(structure, new Vector3(2f, 0f, 0f), new Vector3(1f, 2f, 0.25f))]));
        Assert.False(structure.CanPlaceSpatialBlocks([
            MakePlacement(structure, new Vector3(1f, 1.5f, 0f), new Vector3(1f, 2f, 0.25f))]));
    }

    [Fact]
    public void SpatialBatchMustFormOneContinuousFaceConnectedPathToCore()
    {
        var structure = CreateStructure();
        var placements = new[] {
            MakePlacement(structure, new Vector3(1f, 0f, 0f)),
            MakePlacement(structure, new Vector3(2f, 0f, 0f))
        };

        Assert.True(structure.CanPlaceSpatialBlocks(placements));
        Assert.False(structure.CanPlaceSpatialBlocks([
            MakePlacement(structure, new Vector3(1f, 0f, 0f)),
            MakePlacement(structure, new Vector3(3f, 0f, 0f))
        ]));
        Assert.True(structure.TryPlaceSpatialBlocks(placements, out long[] ids));
        Assert.Equal(3, structure.Stats.BlockCount);
        Assert.All(ids, id => Assert.True(structure.IsSpatialBlockConnected(id)));
    }

    [Fact]
    public void RemovingSupportBlockAlsoRemovesDetachedSpatialComponents()
    {
        var structure = CreateStructure();
        var placements = new[] {
            MakePlacement(structure, new Vector3(1f, 0f, 0f)),
            MakePlacement(structure, new Vector3(2f, 0f, 0f))
        };

        Assert.True(structure.TryPlaceSpatialBlocks(placements, out long[] ids));
        Assert.True(structure.TryRemoveSpatialBlock(ids[0]));

        Assert.Equal(1, structure.Stats.BlockCount);
        Assert.False(structure.TryGetSpatialBlock(ids[0], out _));
        Assert.False(structure.TryGetSpatialBlock(ids[1], out _));
        Assert.Equal(10f, structure.Stats.TotalMass);
    }

    [Fact]
    public void FaceContactRequiresAreaAndWorksForRotatedBoxes()
    {
        var core = new BlockInstanceGeometry(Vector3.Zero, BlockDimensions.Unit, Quaternion.Identity);
        var touching = new BlockInstanceGeometry(new Vector3(1f, 0f, 0f), BlockDimensions.Unit, Quaternion.Identity);
        var edgeOnly = new BlockInstanceGeometry(new Vector3(1f, 1f, 0f), BlockDimensions.Unit, Quaternion.Identity);
        var rotated = new BlockInstanceGeometry(
            new Vector3(1f, 0f, 0f), BlockDimensions.Unit,
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2f));

        Assert.True(core.TouchesFace(touching));
        Assert.False(core.TouchesFace(edgeOnly));
        Assert.True(core.TouchesFace(rotated));
    }

    [Fact]
    public void PublishedStructureCopiesFreeformSpatialBlocksAndKeepsConnectivity()
    {
        var registry = CreateRegistry();
        var builder = new BlockStructure("builder", 5, 5, 5, registry);
        var gameplay = new BlockStructure("gameplay", 5, 5, 5, registry);
        Assert.True(builder.TryPlaceSpatialBlocks([
            MakePlacement(builder, new Vector3(1f, 0f, 0f), new Vector3(1f, 2f, 0.25f))
        ], out long[] ids));

        Assert.True(gameplay.TryReplaceContentsFrom(builder));

        Assert.Equal(2, gameplay.Stats.BlockCount);
        Assert.Equal(11f, gameplay.Stats.TotalMass, 5);
        Assert.True(gameplay.TryGetSpatialBlock(ids[0], out SpatialBlock copied));
        Assert.Equal(new Vector3(1f, 2f, 0.25f), copied.Geometry.Dimensions.Value);
        Assert.True(gameplay.IsSpatialBlockConnected(ids[0]));
    }

    [Fact]
    public void ConnectivityCleanupRemovesFreeformBlocksWhenCoreIsDestroyed()
    {
        var structure = CreateStructure();
        var placements = new[] {
            MakePlacement(structure, new Vector3(1f, 0f, 0f)),
            MakePlacement(structure, new Vector3(2f, 0f, 0f))
        };
        Assert.True(structure.TryPlaceSpatialBlocks(placements, out long[] ids));
        Assert.Equal(1, structure.RemoveBlocks([structure.Core]));
        Assert.True(structure.IsDestroyed);

        int removed = BlockConnectivitySystem.DestroyDisconnected(structure);
        Assert.Equal(2, removed);
        Assert.All(ids, id => Assert.False(structure.TryGetSpatialBlock(id, out _)));
        Assert.Equal(0, structure.SpatialBlockCount);
    }
    [Fact]
    public void SpatialRaycastFindsFreeformBlocksButSkipsLegacyGridProjection()
    {
        var structure = CreateStructure();
        Assert.True(structure.TryPlaceSpatialBlocks([
            MakePlacement(structure, new Vector3(1f, 0f, 0f), new Vector3(1f, 2f, 0.25f))
        ], out long[] ids));

        Assert.True(structure.RaycastSpatial(
            new Vector3(4f, 0f, 0f), -Vector3.UnitX, 10f, out SpatialBlockRaycastHit hit));
        Assert.Equal(ids[0], hit.Block.InstanceId);
        Assert.Equal(1.5f, hit.Position.X, 4);
        Assert.Equal(Vector3.UnitX, hit.Normal);

        Assert.True(structure.TryGetSpatialBlock(structure.CoreSpatialInstanceId, out SpatialBlock core));
        Assert.True(structure.IsLegacySpatialBlock(core.InstanceId));
    }

    [Fact]
    public void SpatialGeometryCanResizeWithoutOverlappingOrBreakingConnectivity()
    {
        var structure = CreateStructure();
        Assert.True(structure.TryPlaceSpatialBlocks([
            MakePlacement(structure, new Vector3(1f, 0f, 0f), new Vector3(1f, 2f, 0.25f))
        ], out long[] ids));

        var resized = new BlockInstanceGeometry(
            new Vector3(1.5f, 0f, 0f),
            new BlockDimensions(new Vector3(2f, 2f, 0.25f)),
            Quaternion.Identity);
        Assert.True(structure.TrySetSpatialGeometry(ids[0], resized));
        Assert.Equal(12f, structure.Stats.TotalMass, 4);
        Assert.Equal(200, structure.Stats.MaxHealth);
        Assert.True(structure.IsSpatialBlockConnected(ids[0]));

        var overlapping = new BlockInstanceGeometry(
            new Vector3(1.25f, 0f, 0f),
            new BlockDimensions(new Vector3(2f, 2f, 0.25f)),
            Quaternion.Identity);
        Assert.False(structure.TrySetSpatialGeometry(ids[0], overlapping));
        Assert.True(structure.TryGetSpatialBlock(ids[0], out SpatialBlock current));
        Assert.Equal(resized, current.Geometry);
    }

    [Fact]
    public void SpatialGroupSelectionFollowsFaceContactsAndRemovalIsAtomic()
    {
        var structure = CreateStructure();
        var placements = new[] {
            MakePlacement(structure, new Vector3(1f, 0f, 0f)),
            MakePlacement(structure, new Vector3(2f, 0f, 0f)),
            MakePlacement(structure, new Vector3(3f, 0f, 0f))
        };
        Assert.True(structure.TryPlaceSpatialBlocks(placements, out long[] ids));

        Assert.Equal(ids.Order(), structure.GetSpatialConnectedGroup(ids[0]));
        Assert.Equal(0, structure.RemoveSpatialBlocks([ids[0], ids[0]]));
        Assert.True(structure.TryGetSpatialBlock(ids[0], out _));
        Assert.Equal(3, structure.RemoveSpatialBlocks(ids));
        Assert.Equal(1, structure.SpatialBlockCount);
    }

    [Fact]
    public void AuthoritativeSpatialReplacementPreservesServerIdsAndRemapsLocalLegacyIds()
    {
        var structure = CreateStructure();
        long localCoreId = structure.CoreSpatialInstanceId;
        ushort hullId = structure.Registry.Get("hull").Id;
        var remoteBlock = new SpatialBlock(
            localCoreId,
            new Block(hullId, 100),
            new BlockInstanceGeometry(
                Vector3.UnitX,
                BlockDimensions.Unit,
                Quaternion.Identity));

        Assert.True(structure.TryReplaceSpatialBlocks([remoteBlock]));
        Assert.NotEqual(localCoreId, structure.CoreSpatialInstanceId);
        Assert.True(structure.TryGetSpatialBlock(localCoreId, out SpatialBlock received));
        Assert.Equal(hullId, received.Block.Id);
        Assert.True(structure.IsSpatialBlockConnected(localCoreId));
        Assert.True(structure.TryGetSpatialBlock(structure.CoreSpatialInstanceId, out SpatialBlock core));
        Assert.Equal(structure.Registry.DefaultCore.Id, core.Block.Id);
    }

    [Fact]
    public void SpatialResizeKeepsExplicitPositiveXFaceFixed()
    {
        var structure = CreateStructure();
        Assert.True(structure.TryPlaceSpatialBlocks([
            MakePlacement(structure, Vector3.UnitX)
        ], out long[] ids));

        Assert.True(structure.TryResizeSpatialBlock(
            ids[0],
            new BlockDimensions(new Vector3(2f, 1f, 1f)),
            SpatialBlockFace.PositiveX));

        Assert.True(structure.TryGetSpatialBlock(ids[0], out SpatialBlock resized));
        Assert.Equal(new Vector3(1.5f, 0f, 0f), resized.Geometry.Center);
        Assert.Equal(2f, resized.Geometry.Dimensions.X);
        Assert.True(structure.IsSpatialBlockConnected(ids[0]));
    }

    [Theory]
    [InlineData(SpatialBlockFace.NegativeX, -1f, 0f, 0f)]
    [InlineData(SpatialBlockFace.PositiveX, 1f, 0f, 0f)]
    [InlineData(SpatialBlockFace.NegativeY, 0f, -1f, 0f)]
    [InlineData(SpatialBlockFace.PositiveY, 0f, 1f, 0f)]
    [InlineData(SpatialBlockFace.NegativeZ, 0f, 0f, -1f)]
    [InlineData(SpatialBlockFace.PositiveZ, 0f, 0f, 1f)]
    public void FaceAnchoredResizeKeepsOppositeFaceFixedOnAllSixSides(
        SpatialBlockFace face,
        float normalX,
        float normalY,
        float normalZ)
    {
        var structure = CreateStructure();
        Vector3 normal = new(normalX, normalY, normalZ);
        Vector3 originalCenter = normal;
        Quaternion orientation = Quaternion.Identity;
        var placement = new SpatialBlockPlacement(
            structure.Registry.Get("hull").Id,
            new BlockInstanceGeometry(originalCenter, BlockDimensions.Unit, orientation));
        Assert.True(structure.TryPlaceSpatialBlocks([placement], out long[] ids));

        Vector3 newSize = Vector3.One + Vector3.Abs(normal);
        Assert.True(structure.TryResizeSpatialBlock(
            ids[0], new BlockDimensions(newSize), face));

        Assert.True(structure.TryGetSpatialBlock(ids[0], out SpatialBlock resized));
        Vector3 expectedCenter = originalCenter + normal * 0.5f;
        Vector3 originalOppositeFaceCenter = originalCenter - normal * 0.5f;
        Vector3 resizedOppositeFaceCenter = resized.Geometry.Center - normal;
        Assert.Equal(expectedCenter, resized.Geometry.Center);
        Assert.Equal(originalOppositeFaceCenter, resizedOppositeFaceCenter);
        Assert.True(structure.IsSpatialBlockConnected(ids[0]));
    }

    [Fact]
    public void FaceAnchoredResizeCanShrinkTowardTheOppositeFace()
    {
        var structure = CreateStructure();
        Assert.True(structure.TryPlaceSpatialBlocks([
            MakePlacement(structure, Vector3.UnitX)
        ], out long[] ids));

        Assert.True(structure.TryResizeSpatialBlock(
            ids[0],
            new BlockDimensions(new Vector3(0.5f, 1f, 1f)),
            SpatialBlockFace.PositiveX));

        Assert.True(structure.TryGetSpatialBlock(ids[0], out SpatialBlock resized));
        Assert.Equal(new Vector3(0.75f, 0f, 0f), resized.Geometry.Center);
        Assert.Equal(new Vector3(0.5f, 0f, 0f), resized.Geometry.Center - Vector3.UnitX * 0.25f);
        Assert.True(structure.IsSpatialBlockConnected(ids[0]));
    }

    [Fact]
    public void FaceAnchoredResizeUsesBlockLocalAxisForRotatedBlocks()
    {
        var structure = CreateStructure();
        Quaternion orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f);
        Vector3 outward = Vector3.Transform(Vector3.UnitX, orientation);
        var placement = new SpatialBlockPlacement(
            structure.Registry.Get("hull").Id,
            new BlockInstanceGeometry(outward, BlockDimensions.Unit, orientation));
        Assert.True(structure.TryPlaceSpatialBlocks([placement], out long[] ids));

        Vector3 originalOppositeFaceCenter = placement.Geometry.ToStructurePoint(-Vector3.UnitX * 0.5f);
        Assert.True(structure.TryResizeSpatialBlock(
            ids[0],
            new BlockDimensions(new Vector3(2f, 1f, 1f)),
            SpatialBlockFace.PositiveX));

        Assert.True(structure.TryGetSpatialBlock(ids[0], out SpatialBlock resized));
        Vector3 expectedCenter = placement.Geometry.Center + outward * 0.5f;
        Vector3 resizedOppositeFaceCenter = resized.Geometry.ToStructurePoint(-Vector3.UnitX);
        Assert.InRange(Vector3.Distance(expectedCenter, resized.Geometry.Center), 0f, 1e-5f);
        Assert.InRange(Vector3.Distance(originalOppositeFaceCenter, resizedOppositeFaceCenter), 0f, 1e-5f);
        Assert.True(structure.IsSpatialBlockConnected(ids[0]));
    }

    [Fact]
    public void FaceAnchoredResizeRejectsUndefinedFace()
    {
        var structure = CreateStructure();
        Assert.True(structure.TryPlaceSpatialBlocks([
            MakePlacement(structure, Vector3.UnitX)
        ], out long[] ids));

        Assert.False(structure.TryCreateSpatialResizeGeometry(
            ids[0],
            new BlockDimensions(new Vector3(2f, 1f, 1f)),
            (SpatialBlockFace)999,
            out _));
    }

    [Fact]
    public void InvalidAuthoritativeSpatialReplacementPreservesExistingBlocks()
    {
        var structure = CreateStructure();
        Assert.True(structure.TryPlaceSpatialBlocks([
            MakePlacement(structure, Vector3.UnitX)
        ], out long[] ids));
        Assert.True(structure.TryGetSpatialBlock(ids[0], out SpatialBlock original));

        var overlapping = original with
        {
            Geometry = new BlockInstanceGeometry(
                Vector3.Zero,
                original.Geometry.Dimensions,
                original.Geometry.Orientation)
        };

        Assert.False(structure.TryReplaceSpatialBlocks([overlapping]));
        Assert.True(structure.TryGetSpatialBlock(ids[0], out SpatialBlock afterRejectedSnapshot));
        Assert.Equal(original, afterRejectedSnapshot);
        Assert.True(structure.IsSpatialBlockConnected(ids[0]));
    }

    [Fact]
    public void SpatialPlacementBuilderOffsetsNewBlockByItsHalfExtent()
    {
        var target = new BlockInstanceGeometry(
            Vector3.Zero, BlockDimensions.Unit, Quaternion.Identity);
        var dimensions = new BlockDimensions(new Vector3(1f, 2f, 0.25f));

        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            CreateRegistry().Get("hull").Id,
            target,
            new Vector3(0.5f, 0.2f, -0.1f),
            Vector3.UnitX,
            dimensions,
            new SpatialBlockPlacementSettings(SpatialBlockSnapMode.Off, 0.25f),
            out SpatialBlockPlacement placement));

        Assert.Equal(new Vector3(1f, 0.2f, -0.1f), placement.Geometry.Center);
        Assert.Equal(dimensions, placement.Geometry.Dimensions);
        Assert.Equal(Quaternion.Identity, placement.Geometry.Orientation);
    }

    [Fact]
    public void SpatialPlacementBuilderPreservesTargetOrientationOnRotatedFace()
    {
        Quaternion orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f);
        var target = new BlockInstanceGeometry(
            Vector3.Zero, BlockDimensions.Unit, orientation);
        Vector3 normal = Vector3.Transform(Vector3.UnitX, orientation);
        Vector3 hitPoint = normal * 0.5f + new Vector3(0f, 0f, 0.2f);
        var dimensions = new BlockDimensions(new Vector3(2f, 1f, 0.25f));

        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            CreateRegistry().Get("hull").Id,
            target,
            hitPoint,
            normal,
            dimensions,
            new SpatialBlockPlacementSettings(SpatialBlockSnapMode.Off, 0.25f),
            out SpatialBlockPlacement placement));

        Vector3 expectedLocalCenter = new(1.5f, 0f, 0.2f);
        Vector3 expectedCenter = target.Center
            + Vector3.Transform(expectedLocalCenter, orientation);
        Assert.InRange(Vector3.Distance(expectedCenter, placement.Geometry.Center), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(Quaternion.Dot(orientation, placement.Geometry.Orientation)), 0.99999f, 1f);
    }

    [Fact]
    public void SpatialPlacementBuilderRejectsInvalidOrNonFaceNormals()
    {
        var target = new BlockInstanceGeometry(
            Vector3.Zero, BlockDimensions.Unit, Quaternion.Identity);
        var dimensions = BlockDimensions.Unit;
        ushort blockId = CreateRegistry().Get("hull").Id;

        Assert.False(SpatialBlockPlacementBuilder.TryCreateOnFace(
            blockId, target, Vector3.Zero, Vector3.Zero, dimensions,
            new SpatialBlockPlacementSettings(SpatialBlockSnapMode.Off, 0.25f), out _));
        Assert.False(SpatialBlockPlacementBuilder.TryCreateOnFace(
            blockId, target, Vector3.Zero,
            Vector3.Normalize(new Vector3(1f, 1f, 0f)), dimensions,
            new SpatialBlockPlacementSettings(SpatialBlockSnapMode.Off, 0.25f), out _));
        Assert.False(SpatialBlockPlacementBuilder.TryCreateOnFace(
            0, target, Vector3.UnitX * 0.5f, Vector3.UnitX, dimensions,
            new SpatialBlockPlacementSettings(SpatialBlockSnapMode.Off, 0.25f), out _));
    }

    [Fact]
    public void SpatialPlacementBuilderCreatesAConnectedVariableSizedBlock()
    {
        var structure = CreateStructure();
        Assert.True(structure.TryGetSpatialBlock(
            structure.CoreSpatialInstanceId, out SpatialBlock core));
        Vector3 hitPoint = new(0.5f, 0f, 0f);
        ushort blockId = structure.Registry.Get("hull").Id;
        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            blockId,
            core.Geometry,
            hitPoint,
            Vector3.UnitX,
            new BlockDimensions(new Vector3(1f, 2f, 0.25f)),
            new SpatialBlockPlacementSettings(SpatialBlockSnapMode.Local, 0.25f),
            out SpatialBlockPlacement placement));

        Assert.True(structure.TryPlaceSpatialBlocks([placement], out long[] ids));
        Assert.Single(ids);
        Assert.True(structure.IsSpatialBlockConnected(ids[0]));
        Assert.Equal(new Vector3(1f, 0f, 0f), placement.Geometry.Center);
        Assert.Equal(11f, structure.Stats.TotalMass, 5);
    }

    [Fact]
    public void MixedLegacyAndSpatialMoveIsOneUndoableTransaction()
    {
        var structure = CreateStructure();
        SpatialBlockPlacement support = MakePlacement(
            structure,
            new Vector3(0f, 1f, 0f),
            new Vector3(4f, 1f, 1f));
        Assert.True(structure.TryPlaceSpatialBlocks([support], out long[] spatialIds));
        Assert.Single(spatialIds);

        var legacyCell = (X: structure.Core.X, Y: structure.Core.Y + 2, Z: structure.Core.Z);
        Assert.True(structure.PlaceBlockAt(legacyCell.X, legacyCell.Y, legacyCell.Z, "hull"));

        Assert.True(structure.CanMoveMixedBlocks([legacyCell], spatialIds, Vector3.UnitX));
        Assert.True(structure.TryGetSpatialBlock(spatialIds[0], out SpatialBlock beforePreview));
        Assert.Equal(new Vector3(0f, 1f, 0f), beforePreview.Geometry.Center);
        Assert.True(structure.TryMoveMixedBlocks(
            [legacyCell],
            spatialIds,
            Vector3.UnitX));

        Assert.True(structure.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.False(structure.Grid.GetBlock(legacyCell.X + 1, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.True(structure.TryGetSpatialBlock(spatialIds[0], out SpatialBlock moved));
        Assert.Equal(new Vector3(1f, 1f, 0f), moved.Geometry.Center);
        Assert.Equal(0, structure.Stats.DisconnectedCount);

        Assert.True(structure.UndoBuilderEdit());
        Assert.False(structure.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.True(structure.Grid.GetBlock(legacyCell.X + 1, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.True(structure.TryGetSpatialBlock(spatialIds[0], out SpatialBlock restored));
        Assert.Equal(new Vector3(0f, 1f, 0f), restored.Geometry.Center);

        Assert.True(structure.RedoBuilderEdit());
        Assert.True(structure.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.False(structure.Grid.GetBlock(legacyCell.X + 1, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.True(structure.TryGetSpatialBlock(spatialIds[0], out SpatialBlock redone));
        Assert.Equal(new Vector3(1f, 1f, 0f), redone.Geometry.Center);
    }

    [Fact]
    public void RejectedMixedMoveLeavesLegacyAndSpatialGeometryUntouched()
    {
        var structure = CreateStructure();
        SpatialBlockPlacement support = MakePlacement(
            structure,
            new Vector3(0f, 1f, 0f),
            new Vector3(4f, 1f, 1f));
        Assert.True(structure.TryPlaceSpatialBlocks([support], out _));
        var legacyCell = (X: structure.Core.X, Y: structure.Core.Y + 2, Z: structure.Core.Z);
        Assert.True(structure.PlaceBlockAt(legacyCell.X, legacyCell.Y, legacyCell.Z, "hull"));

        long invalidSpatialId = long.MaxValue;
        Assert.False(structure.TryMoveMixedBlocks(
            [legacyCell],
            [invalidSpatialId],
            Vector3.UnitX));

        Assert.False(structure.Grid.GetBlock(legacyCell.X, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.True(structure.Grid.GetBlock(legacyCell.X + 1, legacyCell.Y, legacyCell.Z).IsAir);
        Assert.False(structure.CanUndoBuilderEdit);
    }

    [Fact]
    public void MixedLegacyAndSpatialRotationIsOneUndoableTransaction()
    {
        var structure = CreateStructure();
        SpatialBlockPlacement support = MakePlacement(
            structure,
            new Vector3(0f, 1f, 0f),
            new Vector3(4f, 1f, 1f));
        Assert.True(structure.TryPlaceSpatialBlocks([support], out long[] spatialIds));
        var legacyPivot = (X: structure.Core.X, Y: structure.Core.Y + 2, Z: structure.Core.Z);
        Assert.True(structure.PlaceBlockAt(legacyPivot.X, legacyPivot.Y, legacyPivot.Z, "hull"));

        Assert.True(structure.CanRotateMixedBlocks(
            [legacyPivot], spatialIds, legacyPivot, BlockRotationAxis.Y, 1));
        Assert.True(structure.TryGetSpatialBlock(spatialIds[0], out SpatialBlock beforePreview));
        Assert.Equal(Quaternion.Identity, beforePreview.Geometry.Orientation);
        Assert.True(structure.TryRotateMixedBlocks(
            [legacyPivot],
            spatialIds,
            legacyPivot,
            BlockRotationAxis.Y,
            1));

        Assert.False(structure.Grid.GetBlock(legacyPivot.X, legacyPivot.Y, legacyPivot.Z).IsAir);
        Assert.True(structure.TryGetSpatialBlock(spatialIds[0], out SpatialBlock rotated));
        Assert.Equal(new Vector3(0f, 1f, 0f), rotated.Geometry.Center);
        Assert.NotEqual(Quaternion.Identity, rotated.Geometry.Orientation);
        Assert.Equal(0, structure.Stats.DisconnectedCount);

        Assert.True(structure.UndoBuilderEdit());
        Assert.True(structure.TryGetSpatialBlock(spatialIds[0], out SpatialBlock restored));
        Assert.Equal(Quaternion.Identity, restored.Geometry.Orientation);
        Assert.True(structure.Grid.GetBlock(legacyPivot.X, legacyPivot.Y, legacyPivot.Z).IsAir == false);

        Assert.True(structure.RedoBuilderEdit());
        Assert.True(structure.TryGetSpatialBlock(spatialIds[0], out SpatialBlock redone));
        Assert.NotEqual(Quaternion.Identity, redone.Geometry.Orientation);
    }

    [Fact]
    public void RejectedMixedRotationDoesNotLeaveLegacyGridPartiallyRotated()
    {
        var structure = CreateStructure();
        SpatialBlockPlacement support = MakePlacement(
            structure,
            new Vector3(0f, 1f, 0f),
            new Vector3(4f, 1f, 1f));
        Assert.True(structure.TryPlaceSpatialBlocks([support], out _));
        var legacyPivot = (X: structure.Core.X, Y: structure.Core.Y + 2, Z: structure.Core.Z);
        Assert.True(structure.PlaceBlockAt(legacyPivot.X, legacyPivot.Y, legacyPivot.Z, "hull"));

        Assert.False(structure.TryRotateMixedBlocks(
            [legacyPivot],
            [long.MaxValue],
            legacyPivot,
            BlockRotationAxis.Y,
            1));

        Assert.False(structure.Grid.GetBlock(legacyPivot.X, legacyPivot.Y, legacyPivot.Z).IsAir);
        Assert.True(structure.Grid.GetBlock(legacyPivot.X, legacyPivot.Y, legacyPivot.Z + 1).IsAir);
        Assert.False(structure.CanUndoBuilderEdit);
    }

    [Fact]
    public void MixedLegacyAndSpatialPasteIsOneUndoableTransaction()
    {
        var structure = CreateStructure();
        var legacyPlacement = (
            X: structure.Core.X + 1,
            Y: structure.Core.Y,
            Z: structure.Core.Z,
            BlockId: structure.Registry.Get("hull").Id);
        SpatialBlockPlacement spatialPlacement = MakePlacement(
            structure,
            new Vector3(0f, 1f, 0f));

        Assert.True(structure.CanPlaceMixedBlocks([legacyPlacement], [spatialPlacement]));
        Assert.Equal(1, structure.SpatialBlockCount);
        Assert.True(structure.TryPlaceMixedBlocks([legacyPlacement], [spatialPlacement]));

        Assert.False(structure.Grid.GetBlock(legacyPlacement.X, legacyPlacement.Y, legacyPlacement.Z).IsAir);
        Assert.Equal(1, structure.SpatialBlocks.Count(block => !structure.IsLegacySpatialBlock(block.InstanceId)));
        Assert.Equal(0, structure.Stats.DisconnectedCount);

        Assert.True(structure.UndoBuilderEdit());
        Assert.True(structure.Grid.GetBlock(legacyPlacement.X, legacyPlacement.Y, legacyPlacement.Z).IsAir);
        Assert.Equal(1, structure.SpatialBlockCount);

        Assert.True(structure.RedoBuilderEdit());
        Assert.False(structure.Grid.GetBlock(legacyPlacement.X, legacyPlacement.Y, legacyPlacement.Z).IsAir);
        Assert.Equal(1, structure.SpatialBlocks.Count(block => !structure.IsLegacySpatialBlock(block.InstanceId)));
    }

    [Fact]
    public void MixedPastePreviewDoesNotMutateEitherGeometryStore()
    {
        var structure = CreateStructure();
        var legacyPlacement = (
            X: structure.Core.X + 1,
            Y: structure.Core.Y,
            Z: structure.Core.Z,
            BlockId: structure.Registry.Get("hull").Id);
        SpatialBlockPlacement spatialPlacement = MakePlacement(
            structure,
            new Vector3(0f, 1f, 0f));

        int blockCountBefore = structure.SpatialBlockCount;
        Assert.True(structure.CanPlaceMixedBlocks([legacyPlacement], [spatialPlacement]));

        Assert.True(structure.Grid.GetBlock(legacyPlacement.X, legacyPlacement.Y, legacyPlacement.Z).IsAir);
        Assert.Equal(blockCountBefore, structure.SpatialBlockCount);
        Assert.Equal(0, structure.Stats.DisconnectedCount);
    }

    [Fact]
    public void RejectedMixedPasteDoesNotPlaceLegacyHalf()
    {
        var structure = CreateStructure();
        var legacyPlacement = (
            X: structure.Core.X + 1,
            Y: structure.Core.Y,
            Z: structure.Core.Z,
            BlockId: structure.Registry.Get("hull").Id);
        SpatialBlockPlacement overlapping = MakePlacement(structure, Vector3.Zero);

        Assert.False(structure.CanPlaceMixedBlocks([legacyPlacement], [overlapping]));
        Assert.False(structure.TryPlaceMixedBlocks([legacyPlacement], [overlapping]));
        Assert.True(structure.Grid.GetBlock(legacyPlacement.X, legacyPlacement.Y, legacyPlacement.Z).IsAir);
        Assert.Equal(1, structure.SpatialBlockCount);
        Assert.False(structure.CanUndoBuilderEdit);
    }

    [Fact]
    public void SpatialGroupMovePreservesGeometryAndRejectsOverlapOrDisconnection()
    {
        var structure = CreateStructure();
        var support = new SpatialBlockPlacement(
            structure.Registry.Get("hull").Id,
            new BlockInstanceGeometry(
                Vector3.UnitX,
                new BlockDimensions(new Vector3(1f, 4f, 1f)),
                Quaternion.Identity));
        var root = MakePlacement(structure, new Vector3(2f, -0.5f, 0f));
        var child = MakePlacement(structure, new Vector3(3f, -0.5f, 0f));
        Assert.True(structure.TryPlaceSpatialBlocks([support, root, child], out long[] ids));
        long[] moving = [ids[1], ids[2]];

        Vector3 offset = Vector3.UnitY;
        Assert.True(structure.CanMoveSpatialBlocks(moving, offset));
        Assert.True(structure.TryMoveSpatialBlocks(moving, offset));
        Assert.True(structure.TryGetSpatialBlock(moving[0], out SpatialBlock movedRoot));
        Assert.True(structure.TryGetSpatialBlock(moving[1], out SpatialBlock movedChild));
        Assert.Equal(new Vector3(2f, 0.5f, 0f), movedRoot.Geometry.Center);
        Assert.Equal(new Vector3(3f, 0.5f, 0f), movedChild.Geometry.Center);
        Assert.Equal(BlockDimensions.Unit, movedRoot.Geometry.Dimensions);
        Assert.True(structure.IsSpatialBlockConnected(moving[0]));
        Assert.True(structure.IsSpatialBlockConnected(moving[1]));

        Assert.False(structure.CanMoveSpatialBlocks(moving, -Vector3.UnitX));
        Assert.False(structure.TryMoveSpatialBlocks(moving, -Vector3.UnitX));
        Assert.True(structure.TryGetSpatialBlock(moving[0], out SpatialBlock afterRejectedMove));
        Assert.Equal(movedRoot.Geometry.Center, afterRejectedMove.Geometry.Center);
    }

    [Fact]
    public void SpatialGroupRotationMovesCentersAndRotatesOrientationsAtomically()
    {
        var structure = CreateStructure();
        var first = MakePlacement(
            structure, Vector3.UnitX, new Vector3(1f, 1f, 0.25f));
        var second = MakePlacement(
            structure, new Vector3(2f, 0f, 0f), new Vector3(1f, 1f, 0.25f));
        Assert.True(structure.TryPlaceSpatialBlocks([first, second], out long[] ids));

        Vector3 pivot = Vector3.UnitX;
        Assert.True(structure.CanRotateSpatialBlocks(ids, pivot, BlockRotationAxis.Z, 1));
        Assert.True(structure.TryRotateSpatialBlocks(ids, pivot, BlockRotationAxis.Z, 1));

        Assert.True(structure.TryGetSpatialBlock(ids[0], out SpatialBlock rotatedRoot));
        Assert.True(structure.TryGetSpatialBlock(ids[1], out SpatialBlock rotatedChild));
        Assert.Equal(pivot, rotatedRoot.Geometry.Center);
        Assert.InRange(Vector3.Distance(new Vector3(1f, 1f, 0f), rotatedChild.Geometry.Center), 0f, 1e-5f);
        Quaternion expected = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f);
        Assert.InRange(MathF.Abs(Quaternion.Dot(expected, rotatedChild.Geometry.Orientation)), 0.99999f, 1f);
        Assert.All(ids, id => Assert.True(structure.IsSpatialBlockConnected(id)));
    }

    [Fact]
    public void SpatialGroupSupportsArbitraryAngleRotationAndRejectsInvalidAnglesAtomically()
    {
        var structure = CreateStructure();
        var support = MakePlacement(structure, Vector3.UnitX, new Vector3(1f, 1f, 1f));
        var selected = MakePlacement(structure, new Vector3(2f, 0f, 0f), new Vector3(1f, 1f, 0.25f));
        Assert.True(structure.TryPlaceSpatialBlocks([support, selected], out long[] ids));

        Vector3 pivot = new(2f, 0f, 1f);
        float angle = MathF.PI / 6f;
        Assert.False(structure.CanRotateSpatialBlocks([ids[1]], pivot, BlockRotationAxis.X, float.NaN));
        Assert.False(structure.TryRotateSpatialBlocks([ids[1]], pivot, BlockRotationAxis.X, 0f));
        Assert.False(structure.TryRotateSpatialBlocks([ids[1]], pivot, BlockRotationAxis.X, MathF.Tau));

        Assert.True(structure.CanRotateSpatialBlocks([ids[1]], pivot, BlockRotationAxis.X, angle));
        Assert.True(structure.TryRotateSpatialBlocks([ids[1]], pivot, BlockRotationAxis.X, angle));

        Assert.True(structure.TryGetSpatialBlock(ids[1], out SpatialBlock rotated));
        Quaternion rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, angle);
        Vector3 expectedCenter = pivot + Vector3.Transform(new Vector3(0f, 0f, -1f), rotation);
        Assert.InRange(Vector3.Distance(expectedCenter, rotated.Geometry.Center), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(Quaternion.Dot(rotation, rotated.Geometry.Orientation)), 0.99999f, 1f);
        Assert.True(structure.IsSpatialBlockConnected(ids[0]));
        Assert.True(structure.IsSpatialBlockConnected(ids[1]));
    }

    [Fact]
    public void LegacyBlockCanResizeIntoSpatialGeometryAndKeepItsSupportFace()
    {
        var structure = CreateStructure();
        int x = structure.Core.X + 1;
        int y = structure.Core.Y;
        int z = structure.Core.Z;
        Assert.True(structure.PlaceBlockAt(x, y, z, "hull"));
        Assert.True(structure.TryGetLegacySpatialBlock(x, y, z, out SpatialBlock legacy));
        long instanceId = legacy.InstanceId;

        var dimensions = new BlockDimensions(new Vector3(1f, 2f, 0.5f));
        Assert.True(structure.TryResizeSpatialBlock(instanceId, dimensions, SpatialBlockFace.PositiveX));

        Assert.False(structure.IsLegacySpatialBlock(instanceId));
        Assert.True(structure.Grid.GetBlock(x, y, z).IsAir);
        Assert.True(structure.TryGetSpatialBlock(instanceId, out SpatialBlock resized));
        Assert.Equal(dimensions, resized.Geometry.Dimensions);
        Assert.Equal(new Vector3(1f, 0f, 0f), resized.Geometry.Center);
        Assert.True(structure.IsSpatialBlockConnected(instanceId));
        Assert.Equal(0, structure.Stats.DisconnectedCount);

    }

    [Fact]
    public void LegacyBlockCanRotateItsOwnGeometryWithoutChangingItsSupportContact()
    {
        var structure = CreateStructure();
        int x = structure.Core.X + 1;
        int y = structure.Core.Y;
        int z = structure.Core.Z;
        Assert.True(structure.PlaceBlockAt(x, y, z, "hull"));
        Assert.True(structure.TryGetLegacySpatialBlock(x, y, z, out SpatialBlock legacy));
        long instanceId = legacy.InstanceId;

        Assert.True(structure.TryResizeSpatialBlock(
            instanceId, new BlockDimensions(new Vector3(1f, 2f, 0.5f)), SpatialBlockFace.PositiveX));
        Assert.True(structure.TryGetSpatialBlock(instanceId, out SpatialBlock before));

        Assert.True(structure.CanRotateSpatialBlocks(
            [instanceId], before.Geometry.Center, BlockRotationAxis.X, 1));
        Assert.True(structure.TryRotateSpatialBlocks(
            [instanceId], before.Geometry.Center, BlockRotationAxis.X, 1));

        Assert.False(structure.IsLegacySpatialBlock(instanceId));
        Assert.True(structure.TryGetSpatialBlock(instanceId, out SpatialBlock after));
        Quaternion expected = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2f);
        Assert.InRange(MathF.Abs(Quaternion.Dot(expected, after.Geometry.Orientation)), 0.99999f, 1f);
        Assert.Equal(before.Geometry.Center, after.Geometry.Center);
        Assert.Equal(before.Geometry.Dimensions, after.Geometry.Dimensions);
        Assert.Equal(0, structure.Stats.DisconnectedCount);
    }

    [Fact]
    public void SpatialRemovalCanRemoveAnUnmodifiedLegacyBlock()
    {
        var structure = CreateStructure();
        int x = structure.Core.X + 1;
        int y = structure.Core.Y;
        int z = structure.Core.Z;
        Assert.True(structure.PlaceBlockAt(x, y, z, "hull"));
        Assert.True(structure.TryGetLegacySpatialBlock(x, y, z, out SpatialBlock legacy));

        Assert.Equal(1, structure.RemoveSpatialBlocks([legacy.InstanceId]));
        Assert.True(structure.Grid.GetBlock(x, y, z).IsAir);
        Assert.False(structure.TryGetSpatialBlock(legacy.InstanceId, out _));
        Assert.Equal(1, structure.Stats.BlockCount);
    }

    [Fact]
    public void FixedSizeSpatialBlockCanBePlacedMovedRotatedAndPublished()
    {
        BlockRegistry registry = CreateRegistry();
        var builder = new BlockStructure("builder", 5, 5, 5, registry);
        var gameplay = new BlockStructure("gameplay", 5, 5, 5, registry);
        BlockDefinition fixedDefinition = registry.Get("fixed_hull");
        var placement = new SpatialBlockPlacement(
            fixedDefinition.Id,
            new BlockInstanceGeometry(
                Vector3.UnitX,
                BlockDimensions.Unit,
                Quaternion.Identity));

        Assert.False(fixedDefinition.CanResize);
        Assert.True(builder.CanPlaceSpatialBlocks([placement]));
        Assert.True(builder.TryPlaceSpatialBlocks([placement], out long[] ids));
        Assert.Single(ids);

        Quaternion rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f);
        Assert.True(builder.TryRotateSpatialBlocks(
            ids, Vector3.UnitX, BlockRotationAxis.Z, 1));
        Assert.True(builder.TryGetSpatialBlock(ids[0], out SpatialBlock rotated));
        Assert.InRange(MathF.Abs(Quaternion.Dot(rotation, rotated.Geometry.Orientation)), 0.99999f, 1f);

        Assert.True(gameplay.TryReplaceContentsFrom(builder));
        Assert.True(gameplay.TryGetSpatialBlock(ids[0], out SpatialBlock published));
        Assert.Equal(fixedDefinition.Id, published.Block.Id);
        Assert.InRange(MathF.Abs(Quaternion.Dot(rotation, published.Geometry.Orientation)), 0.99999f, 1f);
        Assert.Equal(0, gameplay.Stats.DisconnectedCount);

        ShipStructureSnapshot saved = SectorSnapshotService.CaptureBuilderRoom(builder);
        BlockStructure restored = SectorSnapshotService.RestoreBuilderRoom(saved, registry, "restored");
        Assert.True(restored.TryGetSpatialBlock(ids[0], out SpatialBlock restoredBlock));
        Assert.Equal(fixedDefinition.Id, restoredBlock.Block.Id);
        Assert.InRange(MathF.Abs(Quaternion.Dot(rotation, restoredBlock.Geometry.Orientation)), 0.99999f, 1f);
    }

    [Fact]
    public void LegacyPromotionResizeCanBeUndoneAndRedoneWithoutLosingGeometry()
    {
        var structure = CreateStructure();
        int x = structure.Core.X + 1;
        int y = structure.Core.Y;
        int z = structure.Core.Z;
        Assert.True(structure.PlaceBlockAt(x, y, z, "hull"));
        Assert.True(structure.TryGetLegacySpatialBlock(x, y, z, out SpatialBlock legacy));
        long id = legacy.InstanceId;
        BlockDimensions resized = new(new Vector3(1f, 2f, 0.5f));

        Assert.True(structure.TryExecuteBuilderEdit(() => structure.TryResizeSpatialBlock(id, resized, SpatialBlockFace.PositiveX)));
        Assert.False(structure.IsLegacySpatialBlock(id));
        Assert.True(structure.Grid.GetBlock(x, y, z).IsAir);
        Assert.True(structure.TryGetSpatialBlock(id, out SpatialBlock promoted));
        Assert.Equal(resized, promoted.Geometry.Dimensions);

        Assert.True(structure.UndoBuilderEdit());
        Assert.True(structure.IsLegacySpatialBlock(id));
        Assert.False(structure.Grid.GetBlock(x, y, z).IsAir);
        Assert.True(structure.TryGetSpatialBlock(id, out SpatialBlock restoredLegacy));
        Assert.Equal(BlockDimensions.Unit, restoredLegacy.Geometry.Dimensions);

        Assert.True(structure.RedoBuilderEdit());
        Assert.False(structure.IsLegacySpatialBlock(id));
        Assert.True(structure.Grid.GetBlock(x, y, z).IsAir);
        Assert.True(structure.TryGetSpatialBlock(id, out SpatialBlock restoredSpatial));
        Assert.Equal(resized, restoredSpatial.Geometry.Dimensions);
    }

    [Fact]
    public void BuilderSpatialRaycastCanTargetLegacyBlocksWithoutUsingGridDda()
    {
        var structure = CreateStructure();
        int x = structure.Core.X + 1;
        Assert.True(structure.PlaceBlockAt(x, structure.Core.Y, structure.Core.Z, "hull"));

        Vector3 localOrigin = new(3f, 0f, 0f);
        Vector3 worldOrigin = Vector3.Transform(localOrigin, structure.WorldMatrix);
        Vector3 worldDirection = Vector3.Normalize(
            Vector3.TransformNormal(-Vector3.UnitX, structure.WorldMatrix));

        Assert.False(structure.RaycastSpatial(
            worldOrigin, worldDirection, 10f, out _));

        Assert.True(structure.RaycastSpatial(
            worldOrigin, worldDirection, 10f, out SpatialBlockRaycastHit hit,
            includeLegacy: true));
        Assert.Equal("hull", structure.Registry.Find(hit.Block.Block.Id)!.PrototypeId);
        Assert.True(structure.IsLegacySpatialBlock(hit.Block.InstanceId));
    }

    [Fact]
    public void SpatialConnectedGroupIncludesUntouchedLegacyBlocks()
    {
        var structure = CreateStructure();
        int x = structure.Core.X + 1;
        int y = structure.Core.Y;
        int z = structure.Core.Z;
        Assert.True(structure.PlaceBlockAt(x, y, z, "hull"));
        Assert.True(structure.PlaceBlockAt(x + 1, y, z, "hull"));
        Assert.True(structure.TryGetLegacySpatialBlock(x, y, z, out SpatialBlock first));
        Assert.True(structure.TryGetLegacySpatialBlock(x + 1, y, z, out SpatialBlock second));

        IReadOnlyList<long> group = structure.GetSpatialConnectedGroup(first.InstanceId);

        Assert.Equal(new[] { first.InstanceId, second.InstanceId }.Order(), group);
        Assert.All(group, instanceId => Assert.True(structure.IsSpatialBlockConnected(instanceId)));
    }

}
