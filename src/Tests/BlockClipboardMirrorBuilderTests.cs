using System.Numerics;
using Engine.Prototypes;
using Engine.Structures;
using Engine.World;
using GameShared.Content;
using GameShared.Systems;
using Xunit;

namespace Starforge.Tests;

public sealed class BlockClipboardMirrorBuilderTests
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
            id: wedge_hull
            name: Wedge Hull
            components:
              - type: shipBlock
                properties:
                  mass: "2"
                  maxHealth: "100"
                  shape: "wedge"
            """);
        return BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());
    }

    [Fact]
    public void MirrorsGridAlignedBoxWithoutPromotingIt()
    {
        BlockRegistry registry = CreateRegistry();
        var legacy = new[]
        {
            new BlockClipboardLegacyEntry(1, 0, 0, registry.Get("hull").Id)
        };

        Assert.True(BlockClipboardMirrorBuilder.TryMirror(
            registry, legacy, [], Vector3.UnitX, 0f,
            out BlockClipboardLegacyEntry[] mirroredLegacy,
            out BlockClipboardSpatialEntry[] mirroredSpatial,
            out string message), message);

        Assert.Equal(new BlockClipboardLegacyEntry(-1, 0, 0, registry.Get("hull").Id),
            Assert.Single(mirroredLegacy));
        Assert.Empty(mirroredSpatial);
    }

    [Fact]
    public void PromotesMirroredLegacyWedgeToSpatialClipboardWithOppositeHandedness()
    {
        BlockRegistry registry = CreateRegistry();
        var legacy = new[]
        {
            new BlockClipboardLegacyEntry(1, 0, 0, registry.Get("wedge_hull").Id)
        };

        Assert.True(BlockClipboardMirrorBuilder.TryMirror(
            registry, legacy, [], Vector3.UnitX, 0f,
            out BlockClipboardLegacyEntry[] mirroredLegacy,
            out BlockClipboardSpatialEntry[] mirroredSpatial,
            out string message), message);

        Assert.Empty(mirroredLegacy);
        BlockClipboardSpatialEntry mirrored = Assert.Single(mirroredSpatial);
        Assert.Equal(new Vector3(-1f, 0f, 0f), mirrored.RelativeCenter);
        Assert.Equal(BlockShapeKind.MirroredWedge, mirrored.ShapeOverride);
    }

    [Fact]
    public void KeepsPromotedLegacyClipboardRootAsFirstSpatialEntry()
    {
        BlockRegistry registry = CreateRegistry();
        ushort wedgeId = registry.Get("wedge_hull").Id;
        // Намеренно передаём root последним: порядок HashSet при копировании не гарантирован.
        var legacy = new[]
        {
            new BlockClipboardLegacyEntry(1, 0, 0, wedgeId),
            new BlockClipboardLegacyEntry(0, 0, 0, wedgeId)
        };

        Assert.True(BlockClipboardMirrorBuilder.TryMirror(
            registry, legacy, [], Vector3.UnitX, 0f,
            out BlockClipboardLegacyEntry[] mirroredLegacy,
            out BlockClipboardSpatialEntry[] mirroredSpatial,
            out string message), message);

        Assert.Empty(mirroredLegacy);
        Assert.Equal(2, mirroredSpatial.Length);
        Assert.Equal(Vector3.Zero, mirroredSpatial[0].RelativeCenter);
        Assert.Equal(new Vector3(-1f, 0f, 0f), mirroredSpatial[1].RelativeCenter);
    }

    [Fact]
    public void PromotesLegacyBoxWhenArbitraryPlaneMovesItOffTheGrid()
    {
        BlockRegistry registry = CreateRegistry();
        var legacy = new[]
        {
            new BlockClipboardLegacyEntry(1, 0, 0, registry.Get("hull").Id)
        };

        // Ненормализованная normal (2,0,0) означает ту же X-плоскость;
        // offset измеряется в метрах вдоль нормализованной нормали.
        Assert.True(BlockClipboardMirrorBuilder.TryMirror(
            registry, legacy, [], new Vector3(2f, 0f, 0f), 0.25f,
            out BlockClipboardLegacyEntry[] mirroredLegacy,
            out BlockClipboardSpatialEntry[] mirroredSpatial,
            out string message), message);

        Assert.Empty(mirroredLegacy);
        BlockClipboardSpatialEntry mirrored = Assert.Single(mirroredSpatial);
        Assert.InRange(MathF.Abs(mirrored.RelativeCenter.X - -0.5f), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(mirrored.RelativeCenter.Y), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(mirrored.RelativeCenter.Z), 0f, 1e-4f);
    }

    [Fact]
    public void PromotesIntegerCenteredBoxWhenMirroringRotatesItsConvexGeometry()
    {
        BlockRegistry registry = CreateRegistry();
        var legacy = new[]
        {
            new BlockClipboardLegacyEntry(25, 0, 0, registry.Get("hull").Id)
        };

        // Reflection with a 3:4 normal maps the center (25,0,0) to (7,-24,0),
        // which is grid-aligned, but rotates the cube away from the legacy axes.
        Assert.True(BlockClipboardMirrorBuilder.TryMirror(
            registry, legacy, [], new Vector3(3f, 4f, 0f), 0f,
            out BlockClipboardLegacyEntry[] mirroredLegacy,
            out BlockClipboardSpatialEntry[] mirroredSpatial,
            out string message), message);

        Assert.Empty(mirroredLegacy);
        BlockClipboardSpatialEntry mirrored = Assert.Single(mirroredSpatial);
        Assert.InRange(
            Vector3.Distance(mirrored.RelativeCenter, new Vector3(7f, -24f, 0f)),
            0f,
            1e-4f);

        var rotated = new SpatialBlockPlacement(
            mirrored.BlockId,
            new BlockInstanceGeometry(
                mirrored.RelativeCenter,
                mirrored.Dimensions,
                mirrored.RelativeOrientation),
            mirrored.ShapeOverride);
        var axisAligned = new SpatialBlockPlacement(
            mirrored.BlockId,
            new BlockInstanceGeometry(
                new Vector3(7f, -24f, 0f),
                BlockDimensions.Unit,
                Quaternion.Identity));
        Assert.False(SpatialBlockMirrorBuilder.HasSameOccupiedGeometry(
            rotated, BlockShapeKind.Box, axisAligned, BlockShapeKind.Box));
    }

    [Fact]
    public void MirrorsSpatialClipboardAndPreservesShapeAndDimensions()
    {
        BlockRegistry registry = CreateRegistry();
        var spatial = new[]
        {
            new BlockClipboardSpatialEntry(
                registry.Get("wedge_hull").Id,
                new Vector3(2f, 1f, -3f),
                new BlockDimensions(new Vector3(2f, 0.75f, 1.25f)),
                Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.2f, -0.3f, 0.4f)))
        };

        Assert.True(BlockClipboardMirrorBuilder.TryMirror(
            registry, [], spatial, new Vector3(1f, 2f, -1f), 0.35f,
            out BlockClipboardLegacyEntry[] mirroredLegacy,
            out BlockClipboardSpatialEntry[] mirroredSpatial,
            out string message), message);

        Assert.Empty(mirroredLegacy);
        BlockClipboardSpatialEntry mirrored = Assert.Single(mirroredSpatial);
        Assert.Equal(spatial[0].Dimensions, mirrored.Dimensions);
        Assert.Equal(BlockShapeKind.MirroredWedge, mirrored.ShapeOverride);
        Assert.NotEqual(spatial[0].RelativeCenter, mirrored.RelativeCenter);
    }

    [Fact]
    public void MirrorsMixedClipboardWithoutDroppingEitherRepresentation()
    {
        BlockRegistry registry = CreateRegistry();
        var legacy = new[]
        {
            new BlockClipboardLegacyEntry(1, 0, 0, registry.Get("hull").Id)
        };
        var spatial = new[]
        {
            new BlockClipboardSpatialEntry(
                registry.Get("hull").Id,
                new Vector3(0f, 2f, 0f),
                BlockDimensions.Unit,
                Quaternion.Identity)
        };

        Assert.True(BlockClipboardMirrorBuilder.TryMirror(
            registry, legacy, spatial, Vector3.UnitX, 0f,
            out BlockClipboardLegacyEntry[] mirroredLegacy,
            out BlockClipboardSpatialEntry[] mirroredSpatial,
            out string message), message);

        Assert.Equal(-1, Assert.Single(mirroredLegacy).X);
        Assert.Equal(new Vector3(0f, 2f, 0f), Assert.Single(mirroredSpatial).RelativeCenter);
    }

    [Fact]
    public void SymmetricClipboardOnMirrorPlaneIsANoOp()
    {
        BlockRegistry registry = CreateRegistry();
        var legacy = new[]
        {
            new BlockClipboardLegacyEntry(0, 1, 0, registry.Get("hull").Id)
        };

        Assert.False(BlockClipboardMirrorBuilder.TryMirror(
            registry, legacy, [], Vector3.UnitX, 0f,
            out BlockClipboardLegacyEntry[] mirroredLegacy,
            out BlockClipboardSpatialEntry[] mirroredSpatial,
            out _));

        Assert.Empty(mirroredLegacy);
        Assert.Empty(mirroredSpatial);
    }

    [Fact]
    public void RejectsInvalidNormalOffsetAndUnknownPrototypeWithoutPartialOutput()
    {
        BlockRegistry registry = CreateRegistry();
        var legacy = new[]
        {
            new BlockClipboardLegacyEntry(1, 0, 0, registry.Get("hull").Id)
        };

        Assert.False(BlockClipboardMirrorBuilder.TryMirror(
            registry, legacy, [], Vector3.Zero, 0f, out _, out _, out _));
        Assert.False(BlockClipboardMirrorBuilder.TryMirror(
            registry, legacy, [], Vector3.UnitX, float.NaN, out _, out _, out _));
        Assert.False(BlockClipboardMirrorBuilder.TryMirror(
            registry, [new BlockClipboardLegacyEntry(1, 0, 0, ushort.MaxValue)], [],
            Vector3.UnitX, 0f, out _, out _, out _));
    }
}
