using System.Numerics;
using Engine.Entities;
using Engine.Prototypes;
using Engine.Structures;
using Engine.World;
using GameShared.Content;
using GameShared.Networking;
using Xunit;

namespace Starforge.Tests;

public sealed class BlockShapeFoundationTests
{
    [Theory]
    [InlineData(BlockShapeKind.Box, 1d)]
    [InlineData(BlockShapeKind.Wedge, 0.5d)]
    [InlineData(BlockShapeKind.CornerWedge, 1d / 6d)]
    [InlineData(BlockShapeKind.BeveledBox, 5d / 6d)]
    [InlineData(BlockShapeKind.MirroredWedge, 0.5d)]
    [InlineData(BlockShapeKind.MirroredCornerWedge, 1d / 6d)]
    public void BuiltInShapesProduceClosedConvexGeometry(BlockShapeKind kind, double expectedVolume)
    {
        ConvexBlockShape shape = ConvexBlockShapeLibrary.Get(kind);

        Assert.Equal(kind, shape.Kind);
        Assert.True(shape.Vertices.Count >= 4);
        Assert.True(shape.Faces.Count >= 4);
        Assert.Equal(expectedVolume, shape.NormalizedVolume, 5);

        foreach (Vector3 vertex in shape.Vertices)
        {
            Assert.InRange(vertex.X, -0.5f, 0.5f);
            Assert.InRange(vertex.Y, -0.5f, 0.5f);
            Assert.InRange(vertex.Z, -0.5f, 0.5f);
            Assert.True(shape.ContainsNormalizedPoint(vertex));
        }

        foreach (ConvexShapeFace face in shape.Faces)
        {
            Assert.True(face.VertexIndices.Count >= 3);
            Vector3 first = shape.Vertices[face.VertexIndices[0]];
            Vector3 second = shape.Vertices[face.VertexIndices[1]];
            Vector3 third = shape.Vertices[face.VertexIndices[2]];
            Vector3 winding = Vector3.Cross(second - first, third - first);
            Assert.True(Vector3.Dot(winding, face.Normal) > 0f);
        }
    }

    [Theory]
    [InlineData(BlockShapeKind.Box, true)]
    [InlineData(BlockShapeKind.Wedge, true)]
    [InlineData(BlockShapeKind.CornerWedge, false)]
    [InlineData(BlockShapeKind.BeveledBox, true)]
    [InlineData(BlockShapeKind.MirroredWedge, true)]
    [InlineData(BlockShapeKind.MirroredCornerWedge, false)]
    public void ShapeContainmentUsesItsRealHalfSpaces(BlockShapeKind kind, bool containsCenter)
    {
        ConvexBlockShape shape = ConvexBlockShapeLibrary.Get(kind);

        Assert.Equal(containsCenter, shape.ContainsNormalizedPoint(Vector3.Zero));
    }

    [Fact]
    public void SupportPointReturnsTheFurthestShapeVertexInRequestedDirection()
    {
        foreach (BlockShapeKind kind in ConvexBlockShapeLibrary.SupportedKinds)
        {
            ConvexBlockShape shape = ConvexBlockShapeLibrary.Get(kind);
            Vector3 direction = Vector3.Normalize(new Vector3(1f, 2f, -3f));
            Vector3 support = shape.GetSupportPoint(direction);
            float supportProjection = Vector3.Dot(support, direction);

            Assert.Equal(
                shape.Vertices.Max(vertex => Vector3.Dot(vertex, direction)),
                supportProjection,
                5);
        }
    }

    [Fact]
    public void ShapeBoundsAndSupportRespectInstanceScaleAndOrientation()
    {
        ConvexBlockShape wedge = ConvexBlockShapeLibrary.Get(BlockShapeKind.Wedge);
        Quaternion rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f);
        var geometry = new BlockInstanceGeometry(
            new Vector3(2f, 3f, 4f),
            new BlockDimensions(new Vector3(2f, 1f, 0.5f)),
            rotation);

        (Vector3 min, Vector3 max) = wedge.GetAxisAlignedBounds(geometry);
        Assert.InRange(Vector3.Distance(new Vector3(1.5f, 2f, 3.75f), min), 0f, 1e-5f);
        Assert.InRange(Vector3.Distance(new Vector3(2.5f, 4f, 4.25f), max), 0f, 1e-5f);

        Vector3 support = wedge.GetSupportPoint(geometry, Vector3.UnitX);
        Assert.True(wedge.ContainsPoint(geometry, support));
        Assert.Equal(max.X, support.X, 5);
    }

    [Fact]
    public void ConvexMassPropertiesIntegrateWedgeAndTetrahedronExactly()
    {
        ConvexShapeMassProperties wedge = ConvexBlockShapeLibrary.Get(BlockShapeKind.Wedge)
            .CalculateMassProperties(BlockDimensions.Unit, density: 2d);

        Assert.Equal(0.5d, wedge.Volume, 6);
        Assert.Equal(1d, wedge.Mass, 6);
        Assert.Equal(new Vector3(-1f / 6f, -1f / 6f, 0f), wedge.CenterOffset);
        Assert.Equal(5d / 36d, wedge.Ixx, 6);
        Assert.Equal(5d / 36d, wedge.Iyy, 6);
        Assert.Equal(1d / 9d, wedge.Izz, 6);
        Assert.Equal(1d / 36d, wedge.Ixy, 6);
        Assert.Equal(0d, wedge.Ixz, 6);
        Assert.Equal(0d, wedge.Iyz, 6);

        ConvexShapeMassProperties tetrahedron = ConvexBlockShapeLibrary.Get(BlockShapeKind.CornerWedge)
            .CalculateMassProperties(BlockDimensions.Unit, density: 6d);

        Assert.Equal(1d / 6d, tetrahedron.Volume, 6);
        Assert.Equal(1d, tetrahedron.Mass, 6);
        Assert.Equal(new Vector3(-0.25f), tetrahedron.CenterOffset);
        Assert.Equal(3d / 40d, tetrahedron.Ixx, 6);
        Assert.Equal(3d / 40d, tetrahedron.Iyy, 6);
        Assert.Equal(3d / 40d, tetrahedron.Izz, 6);
        Assert.Equal(1d / 80d, tetrahedron.Ixy, 6);
        Assert.Equal(1d / 80d, tetrahedron.Ixz, 6);
        Assert.Equal(1d / 80d, tetrahedron.Iyz, 6);
    }

    [Fact]
    public void ConvexMassPropertiesRespectNonUniformInstanceDimensions()
    {
        ConvexShapeMassProperties properties = ConvexBlockShapeLibrary.Get(BlockShapeKind.Wedge)
            .CalculateMassProperties(
                new BlockDimensions(new Vector3(2f, 1f, 0.5f)),
                density: 2d);

        Assert.Equal(0.5d, properties.Volume, 6);
        Assert.Equal(1d, properties.Mass, 6);
        Assert.Equal(new Vector3(-1f / 3f, -1f / 6f, 0f), properties.CenterOffset);
        Assert.True(properties.Ixx > 0d);
        Assert.True(properties.Iyy > 0d);
        Assert.True(properties.Izz > 0d);
        Assert.NotEqual(0d, properties.Ixy);
    }

    [Fact]
    public void BlockStructureUsesShapeCentroidMassVolumeAndMaximumHealth()
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml("""
            id: core
            components:
              - type: shipBlock
                properties:
                  mass: "10"
                  maxHealth: "100"
                  isCore: "true"
            """);
        prototypes.LoadYaml("""
            id: wedge
            components:
              - type: shipBlock
                properties:
                  mass: "2"
                  maxHealth: "100"
                  shape: "wedge"
            """);
        BlockRegistry registry = BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());
        var structure = new BlockStructure("wedge-mass-properties", 5, 5, 5, registry);
        ushort wedgeId = registry.Get("wedge").Id;

        Assert.Equal((ushort)50, registry.Get("wedge").GetMaximumHealth(BlockDimensions.Unit));
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X + 1, structure.Core.Y, structure.Core.Z, wedgeId));

        StructureStats stats = structure.Stats;
        Assert.Equal(11f, stats.TotalMass, 5);
        Assert.Equal(1.5f, stats.TotalVolume, 5);
        Assert.Equal(5f / 66f, stats.CenterOfMass.X, 5);
        Assert.Equal(-1f / 66f, stats.CenterOfMass.Y, 5);
        Assert.Equal(0f, stats.CenterOfMass.Z, 5);
        Assert.Equal(150, stats.TotalHealth);
        Assert.Equal(150, stats.MaxHealth);
        Assert.Equal(50, structure.Grid.GetBlock(
            structure.Core.X + 1, structure.Core.Y, structure.Core.Z).Health);
        Assert.True(stats.InertiaTensor.Ixy > 0d);
    }

    [Fact]
    public void SpatialShapeOverrideIsPerInstanceAndFlowsThroughNetworkState()
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml("""
            id: core
            components:
              - type: shipBlock
                properties:
                  mass: "10"
                  maxHealth: "100"
                  isCore: "true"
            """);
        prototypes.LoadYaml("""
            id: hull
            components:
              - type: shipBlock
                properties:
                  mass: "2"
                  maxHealth: "100"
            """);
        BlockRegistry registry = BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());
        ushort coreId = registry.Get("core").Id;
        ushort hullId = registry.Get("hull").Id;
        var structure = new BlockStructure("shape-override", 5, 5, 5, registry);
        var geometry = new BlockInstanceGeometry(new Vector3(1f, 0f, 0f), BlockDimensions.Unit, Quaternion.Identity);

        var requested = new SpatialBlockPlacement(hullId, geometry, BlockShapeKind.Wedge);
        SpatialBlockPlacementData placementData = SpatialBlockPlacementData.From(requested);
        Assert.True(placementData.IsValid);
        Assert.True(placementData.TryToPlacement(registry, out SpatialBlockPlacement decodedPlacement));
        Assert.Equal(BlockShapeKind.Wedge, decodedPlacement.ShapeOverride);
        Assert.True(structure.TryPlaceSpatialBlocks([decodedPlacement], out long[] ids));

        long placedId = Assert.Single(ids);
        SpatialBlock placed = Assert.Single(
            structure.EnumerateSpatialBlocks(), block => block.InstanceId == placedId);
        Assert.Equal(BlockShapeKind.Wedge, placed.ShapeOverride);
        Assert.Equal(BlockShapeKind.Box, registry.Get("hull").Shape);
        Assert.Equal(BlockShapeKind.Wedge, structure.GetSpatialBlockShape(placed).Kind);
        Assert.Equal(11f, structure.Stats.TotalMass, 5);
        Assert.Equal(1.5f, structure.Stats.TotalVolume, 5);
        Assert.Equal(150, structure.Stats.MaxHealth);

        SpatialBlockState state = SpatialBlockState.From(placed);
        Assert.Equal(BlockShapeKind.Wedge, state.ShapeOverride);
        Assert.True(state.TryToSpatialBlock(registry, out SpatialBlock replicated));
        Assert.Equal(BlockShapeKind.Wedge, replicated.ShapeOverride);

        var remoteSnapshot = new RemoteShipState(
            EntityId: 7,
            SizeX: 5, SizeY: 5, SizeZ: 5,
            Blocks: [new BlockState(2, 2, 2, coreId, 100)],
            SpatialBlocks: [state],
            GeometryRevision: 1);
        Assert.True(RemoteShipGeometrySynchronizer.IsValidSnapshot(remoteSnapshot, registry));
        Assert.False((placementData with { ShapeOverride = (BlockShapeKind)999 }).IsValid);
    }

    [Fact]
    public void ShipBlockPrototypeDefaultsToBoxAndCanDeclareShapeMetadata()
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
                  shape: "wedge"
            """);
        prototypes.LoadYaml("""
            id: beveled_hull
            name: Beveled Hull
            components:
              - type: shipBlock
                properties:
                  mass: "2"
                  maxHealth: "100"
                  shape: "BeveledBox"
            """);

        BlockRegistry registry = BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());

        BlockDefinition core = registry.Get("core");
        BlockDefinition hull = registry.Get("hull");
        BlockDefinition beveled = registry.Get("beveled_hull");
        Assert.Equal(BlockShapeKind.Box, core.Shape);
        Assert.Equal(BlockShapeKind.Wedge, hull.Shape);
        Assert.Equal(BlockShapeKind.BeveledBox, beveled.Shape);
        Assert.Same(ConvexBlockShapeLibrary.Get(BlockShapeKind.Wedge), hull.ShapeGeometry);
        Assert.Equal(0.5d, hull.ShapeGeometry.NormalizedVolume, 5);
    }

    [Fact]
    public void ExampleModLoadsBuildableConvexHullPrototypesWithShapeScaledMassAndHealth()
    {
        GameContent content = ContentLoader.Load();

        BlockDefinition wedge = content.Blocks.Get("example_wedge_hull");
        BlockDefinition corner = content.Blocks.Get("example_corner_wedge_hull");
        BlockDefinition beveled = content.Blocks.Get("example_beveled_hull");

        Assert.True(wedge.Buildable);
        Assert.True(corner.Buildable);
        Assert.True(beveled.Buildable);
        Assert.Equal(BlockShapeKind.Wedge, wedge.Shape);
        Assert.Equal(BlockShapeKind.CornerWedge, corner.Shape);
        Assert.Equal(BlockShapeKind.BeveledBox, beveled.Shape);

        Assert.Equal((ushort)30, wedge.GetMaximumHealth(BlockDimensions.Unit));
        Assert.Equal((ushort)10, corner.GetMaximumHealth(BlockDimensions.Unit));
        Assert.Equal((ushort)50, beveled.GetMaximumHealth(BlockDimensions.Unit));

        ConvexShapeMassProperties wedgeMass = wedge.ShapeGeometry.CalculateMassProperties(
            BlockDimensions.Unit, wedge.Mass);
        ConvexShapeMassProperties cornerMass = corner.ShapeGeometry.CalculateMassProperties(
            BlockDimensions.Unit, corner.Mass);
        ConvexShapeMassProperties beveledMass = beveled.ShapeGeometry.CalculateMassProperties(
            BlockDimensions.Unit, beveled.Mass);

        Assert.Equal(0.75d, wedgeMass.Mass, 5);
        Assert.Equal(0.25d, cornerMass.Mass, 5);
        Assert.Equal(1.25d, beveledMass.Mass, 5);
        Assert.False(string.IsNullOrWhiteSpace(content.Hash));
    }

    [Fact]
    public void RemoteSnapshotValidationUsesConvexShapeMaximumHealth()
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml("""
            id: core
            components:
              - type: shipBlock
                properties:
                  mass: "10"
                  maxHealth: "100"
                  isCore: "true"
            """);
        prototypes.LoadYaml("""
            id: wedge
            components:
              - type: shipBlock
                properties:
                  mass: "2"
                  maxHealth: "100"
                  shape: "wedge"
            """);
        BlockRegistry registry = BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());
        ushort coreId = registry.Get("core").Id;
        ushort wedgeId = registry.Get("wedge").Id;

        RemoteShipState CreateSnapshot(ushort legacyHealth, ushort spatialHealth) => new(
            EntityId: 7,
            SizeX: 5, SizeY: 5, SizeZ: 5,
            Blocks: [new BlockState(2, 2, 2, coreId, 100),
                     new BlockState(3, 2, 2, wedgeId, legacyHealth)],
            SpatialBlocks:
            [
                new SpatialBlockState(
                    InstanceId: 10,
                    BlockId: wedgeId,
                    Health: spatialHealth,
                    CenterX: 2f, CenterY: 1f, CenterZ: 0f,
                    SizeX: 1f, SizeY: 1f, SizeZ: 1f,
                    RotationX: 0f, RotationY: 0f, RotationZ: 0f, RotationW: 1f)
            ],
            GeometryRevision: 1);

        Assert.True(RemoteShipGeometrySynchronizer.IsValidSnapshot(CreateSnapshot(50, 50), registry));
        Assert.False(RemoteShipGeometrySynchronizer.IsValidSnapshot(CreateSnapshot(51, 50), registry));
        Assert.False(RemoteShipGeometrySynchronizer.IsValidSnapshot(CreateSnapshot(50, 51), registry));
    }

    [Fact]
    public void NonBoxDamageChecksShapeAndDoesNotUseBoxSubdivision()
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml("""
            id: core
            components:
              - type: shipBlock
                properties:
                  mass: "10"
                  maxHealth: "100"
                  isCore: "true"
            """);
        prototypes.LoadYaml("""
            id: wedge
            components:
              - type: shipBlock
                properties:
                  mass: "2"
                  maxHealth: "100"
                  shape: "wedge"
            """);
        BlockRegistry registry = BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());
        var structure = new BlockStructure("wedge-damage", 5, 5, 5, registry);
        int x = structure.Core.X + 1, y = structure.Core.Y, z = structure.Core.Z;
        Assert.True(structure.PlaceBlockAt(x, y, z, registry.Get("wedge").Id));

        Assert.Equal(DamageOutcome.None,
            structure.DamageBlock(x, y, z, new Vector3(0.75f, 0.75f, 0.5f), 10f));
        Assert.Equal((ushort)50, structure.Grid.GetBlock(x, y, z).Health);

        Assert.Equal(DamageOutcome.Damaged,
            structure.DamageBlock(x, y, z, new Vector3(0.25f, 0.25f, 0.5f), 10f));
        Assert.Equal((ushort)40, structure.Grid.GetBlock(x, y, z).Health);
        Assert.Equal(1.5f, structure.Stats.TotalVolume, 5);
        Assert.Equal(1f, structure.Stats.TotalMass - 10f, 5);
        Assert.Equal(140, structure.Stats.TotalHealth);
        Assert.Equal(150, structure.Stats.MaxHealth);
    }

    [Fact]
    public void LegacyGridPlacementUsesActualWedgeFaceArea()
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml("""
            id: core
            components:
              - type: shipBlock
                properties:
                  mass: "10"
                  maxHealth: "100"
                  isCore: "true"
            """);
        prototypes.LoadYaml("""
            id: wedge
            components:
              - type: shipBlock
                properties:
                  mass: "2"
                  maxHealth: "100"
                  shape: "wedge"
            """);
        BlockRegistry registry = BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());
        var structure = new BlockStructure("legacy-wedge", 5, 5, 5, registry);
        ushort wedgeId = registry.Get("wedge").Id;

        Assert.True(structure.PlaceBlockAt(structure.Core.X + 1, structure.Core.Y, structure.Core.Z, wedgeId));
        Assert.Equal(0, structure.Stats.DisconnectedCount);

        Assert.False(structure.CanPlaceBlockAt(
            structure.Core.X + 1,
            structure.Core.Y + 1,
            structure.Core.Z,
            wedgeId));
    }

    [Fact]
    public void LegacyRaycastSkipsEmptyPartOfWedgeCellAndHitsItsActualVolume()
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml("""
            id: core
            components:
              - type: shipBlock
                properties:
                  mass: "10"
                  maxHealth: "100"
                  isCore: "true"
            """);
        prototypes.LoadYaml("""
            id: wedge
            components:
              - type: shipBlock
                properties:
                  mass: "2"
                  maxHealth: "100"
                  shape: "wedge"
            """);
        BlockRegistry registry = BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());
        var structure = new BlockStructure("wedge-raycast", 5, 5, 5, registry);
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X + 1, structure.Core.Y, structure.Core.Z, registry.Get("wedge").Id));

        // Верхняя правая половина OBB-ячейки клина пуста: DDA не должен вернуть ложное попадание.
        Assert.False(structure.Raycast(
            new Vector3(1.25f, 0.25f, 1f),
            -Vector3.UnitZ,
            2f,
            out _));

        // Нижняя левая часть принадлежит клину: возвращается точное пересечение его верхней грани.
        Assert.True(structure.Raycast(
            new Vector3(0.75f, -0.25f, 1f),
            -Vector3.UnitZ,
            2f,
            out BlockRaycastHit hit));
        Assert.Equal(0.5f, hit.Distance, 4);
        Assert.Equal(Vector3.UnitZ, hit.Normal);
        // Legacy BlockRaycastHit.Point is expressed in grid coordinates (structure-local + grid center).
        Assert.Equal(new Vector3(3.25f, 2.25f, 3f), hit.Point);
    }

    [Fact]
    public void BlockStructureRejectsWedgeThatOnlyTouchesAnotherWedgeAlongAnEdge()
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml("""
            id: core
            components:
              - type: shipBlock
                properties:
                  mass: "10"
                  maxHealth: "100"
                  isCore: "true"
            """);
        prototypes.LoadYaml("""
            id: wedge
            components:
              - type: shipBlock
                properties:
                  mass: "2"
                  maxHealth: "100"
                  shape: "wedge"
            """);
        BlockRegistry registry = BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());
        var structure = new BlockStructure("wedge-connectivity", 5, 5, 5, registry);
        ushort wedgeId = registry.Get("wedge").Id;

        var firstWedge = new SpatialBlockPlacement(
            wedgeId,
            new BlockInstanceGeometry(
                new Vector3(1f, 0f, 0f),
                BlockDimensions.Unit,
                Quaternion.Identity));
        Assert.True(structure.TryPlaceSpatialBlocks([firstWedge], out _));
        Assert.Equal(0, structure.Stats.DisconnectedCount);

        var edgeOnlyWedge = new SpatialBlockPlacement(
            wedgeId,
            new BlockInstanceGeometry(
                new Vector3(1.5f, 0.5f, 0f),
                BlockDimensions.Unit,
                Quaternion.Identity));
        Assert.False(structure.CanPlaceSpatialBlocks([edgeOnlyWedge]));
        Assert.Equal(0, structure.Stats.DisconnectedCount);
    }

    [Fact]
    public void UnknownShipBlockShapeIsRejectedDuringPrototypeValidation()
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml("""
            id: core
            components:
              - type: shipBlock
                properties:
                  mass: "10"
                  maxHealth: "100"
                  isCore: "true"
            """);
        prototypes.LoadYaml("""
            id: hull
            components:
              - type: shipBlock
                properties:
                  mass: "2"
                  maxHealth: "100"
                  shape: "pyramid"
            """);

        Assert.Throws<InvalidDataException>(() =>
            GameComponentFactories.CreateDefault().ValidateAll(prototypes));
    }
}
