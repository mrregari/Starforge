using System.Numerics;
using Engine.Entities;
using Engine.Prototypes;
using Engine.Structures;
using Engine.World;
using GameShared.Content;
using Xunit;

namespace Starforge.Tests;

public sealed class BlockSizeFoundationTests
{
    private static BlockRegistry CreateRegistry(bool restrictHullSize = false)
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

        string hullYaml = restrictHullSize
            ? """
                id: hull
                name: Hull
                components:
                  - type: shipBlock
                    properties:
                      mass: "2"
                      maxHealth: "100"
                      canResize: "true"
                      minSize: "0.05,0.10,0.01"
                      maxSize: "4,8,2"
                """
            : """
                id: hull
                name: Hull
                components:
                  - type: shipBlock
                    properties:
                      mass: "2"
                      maxHealth: "100"
                """;
        prototypes.LoadYaml(hullYaml);
        return BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());
    }

    [Fact]
    public void Prototype_DefaultsToVariableDimensionsStartingAtOneCentimeter()
    {
        BlockDefinition hull = CreateRegistry().Get("hull");

        Assert.True(hull.CanResize);
        Assert.Equal(new Vector3(0.01f), hull.MinimumSize);
        Assert.Equal(new Vector3(BlockDimensions.MaximumSupportedDimension), hull.MaximumSize);
        Assert.True(hull.AllowsSize(new Vector3(1f, 2f, 0.25f)));
        Assert.True(hull.AllowsSize(new Vector3(0.01f)));
        Assert.False(hull.AllowsSize(new Vector3(0.009f, 1f, 1f)));
    }

    [Fact]
    public void PrototypeCanRestrictItsAllowedSizeRangePerAxis()
    {
        BlockDefinition hull = CreateRegistry(restrictHullSize: true).Get("hull");

        Assert.Equal(new Vector3(0.05f, 0.10f, 0.01f), hull.MinimumSize);
        Assert.Equal(new Vector3(4f, 8f, 2f), hull.MaximumSize);
        Assert.True(hull.AllowsSize(new Vector3(1f, 2f, 0.25f)));
        Assert.False(hull.AllowsSize(new Vector3(0.04f, 2f, 0.25f)));
        Assert.False(hull.AllowsSize(new Vector3(1f, 9f, 0.25f)));
    }

    [Fact]
    public void FixedPrototypeOnlyAllowsTheUnitReferenceSize()
    {
        BlockDefinition core = CreateRegistry().Get("core");

        Assert.False(core.CanResize);
        Assert.Equal(Vector3.One, core.MinimumSize);
        Assert.Equal(Vector3.One, core.MaximumSize);
        Assert.True(core.AllowsSize(Vector3.One));
        Assert.False(core.AllowsSize(new Vector3(2f, 1f, 1f)));
    }

    [Fact]
    public void PrototypeRejectsInvertedOrUnsupportedSizeRanges()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ShipBlockComponent(
                1f, 10, canResize: true,
                minSize: new Vector3(0.5f),
                maxSize: new Vector3(0.25f)));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ShipBlockComponent(
                1f, 10, canResize: true,
                minSize: new Vector3(0.001f),
                maxSize: new Vector3(1f)));
    }

    [Fact]
    public void BlockDimensionsRejectsValuesBelowOneCentimeterAndNonFiniteValues()
    {
        Assert.Equal(0.01f, new BlockDimensions(new Vector3(0.01f)).X);
        Assert.Throws<ArgumentOutOfRangeException>(() => new BlockDimensions(new Vector3(0.009f, 1f, 1f)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BlockDimensions(new Vector3(float.NaN, 1f, 1f)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BlockDimensions(new Vector3(1f, 1f, float.PositiveInfinity)));
    }

    [Fact]
    public void InstanceGeometrySupportsNonUniformDimensionsAndRotatedPointTests()
    {
        Quaternion rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f);
        var geometry = new BlockInstanceGeometry(
            new Vector3(10f, 20f, 30f),
            new BlockDimensions(new Vector3(1f, 2f, 0.25f)),
            rotation);

        Vector3 inside = geometry.ToStructurePoint(new Vector3(0.4f, 0.8f, 0.1f));
        Vector3 outside = geometry.ToStructurePoint(new Vector3(0.6f, 0f, 0f));

        Assert.True(geometry.ContainsPoint(inside));
        Assert.False(geometry.ContainsPoint(outside));

        (Vector3 min, Vector3 max) = geometry.GetAxisAlignedBounds();
        Vector3 boundsSize = max - min;
        Assert.Equal(2f, boundsSize.X, 4);
        Assert.Equal(1f, boundsSize.Y, 4);
        Assert.Equal(0.25f, boundsSize.Z, 4);
    }

    [Fact]
    public void OrientedGeometryDetectsVolumeOverlapButAllowsFaceTouching()
    {
        var dimensions = BlockDimensions.Unit;
        var first = new BlockInstanceGeometry(Vector3.Zero, dimensions, Quaternion.Identity);
        var overlapping = new BlockInstanceGeometry(new Vector3(0.75f, 0f, 0f), dimensions, Quaternion.Identity);
        var touching = new BlockInstanceGeometry(new Vector3(1f, 0f, 0f), dimensions, Quaternion.Identity);
        var separated = new BlockInstanceGeometry(new Vector3(1.1f, 0f, 0f), dimensions, Quaternion.Identity);

        Assert.True(first.Overlaps(overlapping));
        Assert.False(first.Overlaps(touching));
        Assert.False(first.Overlaps(separated));
    }
}
