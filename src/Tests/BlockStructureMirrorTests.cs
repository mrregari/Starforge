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
        new("mirror-test", 5, 5, 5, CreateRegistry());

    private static SpatialBlockPlacement MakePlacement(
        BlockStructure structure,
        Vector3 center,
        BlockShapeKind? shapeOverride = null,
        string prototypeId = "hull") =>
        new(
            structure.Registry.Get(prototypeId).Id,
            new BlockInstanceGeometry(center, BlockDimensions.Unit, Quaternion.Identity),
            shapeOverride);

    [Fact]
    public void MirrorsSpatialBlockAndPreservesSourceAndGeometryAcrossUndoRedo()
    {
        var structure = CreateStructure();
        Assert.True(structure.TryPlaceSpatialBlocks([
            MakePlacement(structure, Vector3.UnitX, BlockShapeKind.Box)
        ], out long[] sourceIds));
        long sourceId = Assert.Single(sourceIds);
        Assert.True(structure.TryGetSpatialBlock(sourceId, out SpatialBlock sourceBefore));

        Assert.True(structure.TryMirrorSpatialBlocks(
            sourceIds, Vector3.UnitX, 0f, out long[] createdIds, out string message), message);

        long mirroredId = Assert.Single(createdIds);
        Assert.NotEqual(sourceId, mirroredId);
        Assert.True(structure.TryGetSpatialBlock(sourceId, out SpatialBlock sourceAfter));
        Assert.True(structure.TryGetSpatialBlock(mirroredId, out SpatialBlock mirrored));
        Assert.Equal(sourceBefore, sourceAfter);
        Assert.Equal(-Vector3.UnitX, mirrored.Geometry.Center);
        Assert.Equal(sourceBefore.Geometry.Dimensions, mirrored.Geometry.Dimensions);
        Assert.Equal(sourceBefore.Geometry.Orientation, mirrored.Geometry.Orientation);
        Assert.Equal(sourceBefore.Block, mirrored.Block);
        Assert.Equal(BlockShapeKind.Box, mirrored.ShapeOverride);
        Assert.True(structure.IsSpatialBlockConnected(mirroredId));

        Assert.True(structure.UndoBuilderEdit());
        Assert.False(structure.TryGetSpatialBlock(mirroredId, out _));
        Assert.True(structure.TryGetSpatialBlock(sourceId, out _));

        Assert.True(structure.RedoBuilderEdit());
        Assert.True(structure.TryGetSpatialBlock(mirroredId, out SpatialBlock redone));
        Assert.Equal(mirrored, redone);
    }

    [Fact]
    public void MirrorsMixedLegacyAndSpatialSelectionInOneTransaction()
    {
        var structure = CreateStructure();
        var legacyCell = (X: structure.Core.X + 1, Y: structure.Core.Y, Z: structure.Core.Z);
        Assert.True(structure.PlaceBlockAt(legacyCell.X, legacyCell.Y, legacyCell.Z, "hull"));
        Assert.True(structure.TryGetLegacySpatialBlock(
            legacyCell.X, legacyCell.Y, legacyCell.Z, out SpatialBlock legacySource));
        Assert.True(structure.TryPlaceSpatialBlocks([
            MakePlacement(structure, new Vector3(2f, 0f, 0f))
        ], out long[] spatialIds));
        long spatialSourceId = Assert.Single(spatialIds);

        Assert.True(structure.TryMirrorSpatialBlocks(
            [legacySource.InstanceId, spatialSourceId],
            Vector3.UnitX,
            0f,
            out long[] createdIds,
            out string message), message);

        Assert.Equal(2, createdIds.Length);
        Assert.Contains(createdIds, id =>
            structure.TryGetSpatialBlock(id, out SpatialBlock block)
            && Vector3.Distance(block.Geometry.Center, -Vector3.UnitX) < 1e-5f);
        Assert.Contains(createdIds, id =>
            structure.TryGetSpatialBlock(id, out SpatialBlock block)
            && Vector3.Distance(block.Geometry.Center, new Vector3(-2f, 0f, 0f)) < 1e-5f);
        Assert.True(structure.IsLegacySpatialBlock(legacySource.InstanceId));
        Assert.True(structure.TryGetSpatialBlock(spatialSourceId, out _));
        Assert.All(createdIds, id =>
        {
            Assert.False(structure.IsLegacySpatialBlock(id));
            Assert.True(structure.IsSpatialBlockConnected(id));
        });

        Assert.True(structure.UndoBuilderEdit());
        Assert.All(createdIds, id => Assert.False(structure.TryGetSpatialBlock(id, out _)));
        Assert.True(structure.IsLegacySpatialBlock(legacySource.InstanceId));
        Assert.True(structure.TryGetSpatialBlock(spatialSourceId, out _));

        Assert.True(structure.RedoBuilderEdit());
        Assert.All(createdIds, id => Assert.True(structure.TryGetSpatialBlock(id, out _)));
    }

    [Fact]
    public void MirrorPreservesReflectedHandednessOfWedgeShape()
    {
        var structure = CreateStructure();
        Assert.True(structure.TryPlaceSpatialBlocks([
            MakePlacement(structure, Vector3.UnitX, BlockShapeKind.Wedge)
        ], out long[] sourceIds));

        Assert.True(structure.TryMirrorSpatialBlocks(
            sourceIds, Vector3.UnitX, 0f, out long[] createdIds, out string message), message);

        SpatialBlock mirrored = Assert.IsType<SpatialBlock>(
            structure.TryGetSpatialBlock(Assert.Single(createdIds), out SpatialBlock result) ? result : null);
        Assert.Equal(BlockShapeKind.MirroredWedge, mirrored.ShapeOverride);
    }

    [Fact]
    public void RejectsMirrorWhenReflectedGroupWouldOverlapAnotherPrototype()
    {
        var structure = CreateStructure();
        Assert.True(structure.TryPlaceSpatialBlocks([
            MakePlacement(structure, Vector3.UnitX),
            MakePlacement(structure, -Vector3.UnitX, prototypeId: "reinforced_hull")
        ], out long[] existingIds));
        SpatialBlock[] before = existingIds
            .Select(id => structure.TryGetSpatialBlock(id, out SpatialBlock block) ? block : default)
            .ToArray();

        Assert.False(structure.TryMirrorSpatialBlocks(
            [existingIds[0]], Vector3.UnitX, 0f, out long[] createdIds, out _));

        Assert.Empty(createdIds);
        Assert.All(before, block =>
        {
            Assert.True(structure.TryGetSpatialBlock(block.InstanceId, out SpatialBlock current));
            Assert.Equal(block, current);
        });
    }

    [Fact]
    public void RejectsCoreDuplicateAndInvalidPlaneWithoutMutation()
    {
        var structure = CreateStructure();
        Assert.True(structure.TryPlaceSpatialBlocks([
            MakePlacement(structure, Vector3.UnitX)
        ], out long[] ids));
        long sourceId = Assert.Single(ids);
        Assert.True(structure.TryGetSpatialBlock(structure.CoreSpatialInstanceId, out SpatialBlock core));

        Assert.False(structure.TryMirrorSpatialBlocks(
            [core.InstanceId], Vector3.UnitX, 0f, out _, out _));
        Assert.False(structure.TryMirrorSpatialBlocks(
            [sourceId, sourceId], Vector3.UnitX, 0f, out _, out _));
        Assert.False(structure.TryMirrorSpatialBlocks(
            [sourceId], Vector3.Zero, 0f, out _, out _));

        Assert.True(structure.TryGetSpatialBlock(sourceId, out _));
        Assert.False(structure.CanUndoBuilderEdit);
    }
}
