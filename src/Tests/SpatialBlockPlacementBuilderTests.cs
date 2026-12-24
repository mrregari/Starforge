using System.Numerics;
using Engine.Structures;
using Engine.World;
using Xunit;

namespace Starforge.Tests;

public sealed class SpatialBlockPlacementBuilderTests
{
    private static readonly SpatialBlockPlacementSettings NoSnap = new(SpatialBlockSnapMode.Off, 0.25f);
    private static readonly SpatialBlockPlacementSettings LocalSnap = new(SpatialBlockSnapMode.Local, 0.25f);

    [Fact]
    public void NoSnapPreservesExactMouseHitCoordinatesOnSupportFace()
    {
        var target = new BlockInstanceGeometry(Vector3.Zero,
            new BlockDimensions(new Vector3(1f, 2f, 2f)), Quaternion.Identity);
        Vector3 hit = new(0.5f, 0.8f, -0.3f);

        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, hit, Vector3.UnitX, new BlockDimensions(Vector3.One), NoSnap,
            out SpatialBlockPlacement placement));

        Assert.Equal(new Vector3(1f, 0.8f, -0.3f), placement.Geometry.Center);
        Assert.Equal(Vector3.One, placement.Geometry.Dimensions.Value);
        Assert.Equal(Quaternion.Identity, placement.Geometry.Orientation);
    }

    [Fact]
    public void LocalSnapUsesGridOriginAtSupportBlockCenter()
    {
        var target = new BlockInstanceGeometry(new Vector3(4f, -2f, 1f),
            new BlockDimensions(new Vector3(1f, 2f, 2f)), Quaternion.Identity);
        Vector3 hit = new(4.5f, -1.2f, 0.7f);

        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, hit, Vector3.UnitX, new BlockDimensions(Vector3.One),
            new SpatialBlockPlacementSettings(SpatialBlockSnapMode.Local, 0.25f),
            out SpatialBlockPlacement placement));

        Assert.Equal(new Vector3(5f, -1.25f, 0.75f), placement.Geometry.Center);
    }

    [Fact]
    public void LocalSnapUsesSupportBlockLocalAxesWhenRotated()
    {
        Quaternion orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);
        var target = new BlockInstanceGeometry(new Vector3(2f, 1f, -3f),
            new BlockDimensions(new Vector3(1f, 2f, 1f)), orientation);
        Vector3 localHit = new(0.5f, 0.62f, 0.12f);
        Vector3 hit = target.Center + Vector3.Transform(localHit, orientation);
        Vector3 normal = Vector3.Transform(Vector3.UnitX, orientation);

        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, hit, normal, new BlockDimensions(new Vector3(0.5f, 1f, 1f)),
            LocalSnap, out SpatialBlockPlacement placement));

        Assert.InRange(MathF.Abs(Quaternion.Dot(orientation, placement.Geometry.Orientation)), 0.99999f, 1f);
        Vector3 childLocalCenter = Vector3.Transform(
            placement.Geometry.Center - target.Center, Quaternion.Inverse(orientation));
        Assert.Equal(0.75f, childLocalCenter.X, 5);
        Assert.Equal(0.5f, childLocalCenter.Y, 5);
        Assert.Equal(0f, childLocalCenter.Z, 5);
    }

    [Fact]
    public void LocalSnapClampsToLastGridPointThatStillContactsSupportFace()
    {
        var target = new BlockInstanceGeometry(Vector3.Zero,
            new BlockDimensions(new Vector3(1f, 2f, 2f)), Quaternion.Identity);
        var dimensions = new BlockDimensions(new Vector3(1f, 0.7f, 0.7f));
        var settings = new SpatialBlockPlacementSettings(SpatialBlockSnapMode.Local, 0.7f);

        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, new Vector3(0.5f, 0.95f, 0.95f), Vector3.UnitX,
            dimensions, settings, out SpatialBlockPlacement positiveCorner));
        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, new Vector3(0.5f, -0.95f, -0.95f), Vector3.UnitX,
            dimensions, settings, out SpatialBlockPlacement negativeCorner));

        Assert.Equal(new Vector3(1f, 0.7f, 0.7f), positiveCorner.Geometry.Center);
        Assert.Equal(new Vector3(1f, -0.7f, -0.7f), negativeCorner.Geometry.Center);
        Assert.True(positiveCorner.Geometry.Center.Y + 0.35f > 0.95f);
        Assert.True(positiveCorner.Geometry.Center.Z + 0.35f > 0.95f);
    }

    [Fact]
    public void MiddleSnapCentersNewBlockOnSupportBlockRegardlessOfCursorPosition()
    {
        var target = new BlockInstanceGeometry(
            new Vector3(4f, -2f, 1f),
            new BlockDimensions(new Vector3(1f, 2f, 2f)),
            Quaternion.Identity);

        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, new Vector3(4.5f, -1.2f, 0.7f), Vector3.UnitX,
            new BlockDimensions(new Vector3(1f, 0.5f, 0.5f)),
            new SpatialBlockPlacementSettings(SpatialBlockSnapMode.Middle, 0.25f),
            out SpatialBlockPlacement placement));

        Assert.Equal(new Vector3(5f, -2f, 1f), placement.Geometry.Center);
        Assert.True(placement.Geometry.TouchesFace(target));
    }

    [Fact]
    public void MiddleSnapCentersAgainstRotatedSupportInItsLocalAxes()
    {
        Quaternion orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);
        var target = new BlockInstanceGeometry(
            new Vector3(2f, 1f, -3f),
            new BlockDimensions(new Vector3(1f, 2f, 1f)),
            orientation);
        Vector3 localHit = new(0.5f, 0.62f, 0.12f);
        Vector3 hit = target.Center + Vector3.Transform(localHit, orientation);
        Vector3 normal = Vector3.Transform(Vector3.UnitX, orientation);

        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, hit, normal,
            new BlockDimensions(new Vector3(0.5f, 1f, 0.5f)),
            new SpatialBlockPlacementSettings(SpatialBlockSnapMode.Middle, 0.25f),
            out SpatialBlockPlacement placement));

        Vector3 localCenter = Vector3.Transform(
            placement.Geometry.Center - target.Center, Quaternion.Inverse(orientation));
        Assert.InRange(Vector3.Distance(localCenter, new Vector3(0.75f, 0f, 0f)), 0f, 1e-5f);
        Assert.True(placement.Geometry.TouchesFace(target));
    }

    [Fact]
    public void GlobalSnapUsesShipGridOriginInsteadOfSupportCenter()
    {
        var target = new BlockInstanceGeometry(
            Vector3.Zero,
            new BlockDimensions(new Vector3(1f, 2f, 2f)),
            Quaternion.Identity);
        var settings = new SpatialBlockPlacementSettings(
            SpatialBlockSnapMode.Global, 0.25f, new Vector3(0.1f, 0.1f, 0.1f));

        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, new Vector3(0.5f, 0.62f, 0.12f), Vector3.UnitX,
            new BlockDimensions(new Vector3(1f, 0.5f, 0.5f)),
            settings,
            out SpatialBlockPlacement placement));

        Assert.Equal(new Vector3(1f, 0.6f, 0.1f), placement.Geometry.Center);
        Assert.True(placement.Geometry.TouchesFace(target));
    }

    [Fact]
    public void GlobalSnapUsesShipAxesForRotatedSupportFaces()
    {
        Quaternion orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);
        var target = new BlockInstanceGeometry(
            new Vector3(2f, 1f, -3f),
            new BlockDimensions(new Vector3(1f, 2f, 1f)),
            orientation);
        Vector3 localHit = new(0.5f, 0.42f, 0.12f);
        Vector3 hit = target.Center + Vector3.Transform(localHit, orientation);
        Vector3 normal = Vector3.Transform(Vector3.UnitX, orientation);

        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, hit, normal,
            new BlockDimensions(new Vector3(0.5f, 1f, 0.5f)),
            new SpatialBlockPlacementSettings(SpatialBlockSnapMode.Global, 0.5f),
            out SpatialBlockPlacement placement));

        Assert.InRange(
            Vector3.Distance(placement.Geometry.Center, new Vector3(2f, 1.5f, -3.75f)),
            0f,
            1e-5f);
        Assert.True(placement.Geometry.TouchesFace(target));
    }

    [Fact]
    public void VoxelGridSnapsSupportFacingCornerInsteadOfBlockCenter()
    {
        var target = new BlockInstanceGeometry(
            Vector3.Zero,
            new BlockDimensions(new Vector3(1f, 2f, 2f)),
            Quaternion.Identity);
        var dimensions = new BlockDimensions(new Vector3(1f, 0.5f, 0.5f));

        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, new Vector3(0.5f, 0.4f, 0.1f), Vector3.UnitX,
            dimensions,
            new SpatialBlockPlacementSettings(SpatialBlockSnapMode.VoxelGrid, 0.5f),
            out SpatialBlockPlacement voxelPlacement));
        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, new Vector3(0.5f, 0.4f, 0.1f), Vector3.UnitX,
            dimensions,
            new SpatialBlockPlacementSettings(SpatialBlockSnapMode.Global, 0.5f),
            out SpatialBlockPlacement globalPlacement));

        Assert.Equal(new Vector3(1f, 0.25f, 0.25f), voxelPlacement.Geometry.Center);
        Assert.Equal(new Vector3(1f, 0.5f, 0f), globalPlacement.Geometry.Center);
        Assert.NotEqual(globalPlacement.Geometry.Center, voxelPlacement.Geometry.Center);
        Assert.True(voxelPlacement.Geometry.TouchesFace(target));
    }

    [Fact]
    public void VoxelGridAlignsARealCornerOnRotatedSupportFace()
    {
        Quaternion orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);
        var target = new BlockInstanceGeometry(
            Vector3.Zero,
            new BlockDimensions(new Vector3(1f, 2f, 1f)),
            orientation);
        Vector3 localHit = new(0.5f, 0.4f, 0.1f);
        Vector3 hit = target.Center + Vector3.Transform(localHit, orientation);
        Vector3 normal = Vector3.Transform(Vector3.UnitX, orientation);
        var dimensions = new BlockDimensions(new Vector3(0.5f, 0.5f, 0.5f));

        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, hit, normal, dimensions,
            new SpatialBlockPlacementSettings(SpatialBlockSnapMode.VoxelGrid, 0.5f),
            out SpatialBlockPlacement placement));

        Vector3 contactCornerLocal = new(-0.25f, -0.25f, -0.25f);
        Vector3 contactCorner = placement.Geometry.Center
            + Vector3.Transform(contactCornerLocal, placement.Geometry.Orientation);
        Assert.InRange(Vector3.Distance(contactCorner, new Vector3(0f, 0f, -0.5f)), 0f, 1e-5f);
        Assert.True(placement.Geometry.TouchesFace(target));
    }

    [Fact]
    public void GlobalSnapRejectsGridWithoutAnyPointThatCanTouchSupportFace()
    {
        var target = new BlockInstanceGeometry(
            new Vector3(0.5f, 0.5f, 0.5f),
            new BlockDimensions(new Vector3(0.1f, 0.1f, 0.1f)),
            Quaternion.Identity);

        Assert.False(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, new Vector3(0.55f, 0.5f, 0.5f), Vector3.UnitX,
            new BlockDimensions(new Vector3(0.1f, 0.1f, 0.1f)),
            new SpatialBlockPlacementSettings(SpatialBlockSnapMode.Global, 10f),
            out _));
    }

    [Fact]
    public void PlacementRejectsNonFiniteGlobalGridOrigin()
    {
        var target = new BlockInstanceGeometry(
            Vector3.Zero, BlockDimensions.Unit, Quaternion.Identity);

        var settings = new SpatialBlockPlacementSettings(
            SpatialBlockSnapMode.Global, 0.25f, new Vector3(float.NaN, 0f, 0f));

        Assert.False(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, new Vector3(0.5f, 0f, 0f), Vector3.UnitX,
            BlockDimensions.Unit, settings, out _));
    }

    [Fact]
    public void NoSnapAllowsBlockToOverhangSupportFaceWithoutLosingContact()
    {
        var target = new BlockInstanceGeometry(Vector3.Zero,
            new BlockDimensions(new Vector3(1f, 1f, 1f)), Quaternion.Identity);

        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, new Vector3(0.5f, 0.45f, -0.3f), Vector3.UnitX,
            new BlockDimensions(new Vector3(1f, 1f, 1f)), NoSnap,
            out SpatialBlockPlacement placement));

        Assert.Equal(new Vector3(1f, 0.45f, -0.3f), placement.Geometry.Center);
    }

    [Fact]
    public void PlacementCanReuseSupportDimensionsForStandardizedBlocks()
    {
        var target = new BlockInstanceGeometry(new Vector3(4f, -2f, 1f),
            new BlockDimensions(new Vector3(2f, 0.5f, 1.5f)), Quaternion.Identity);

        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, new Vector3(5f, -2f, 1f), Vector3.UnitX,
            target.Dimensions, NoSnap, out SpatialBlockPlacement placement));

        Assert.Equal(target.Dimensions, placement.Geometry.Dimensions);
        Assert.Equal(new Vector3(6f, -2f, 1f), placement.Geometry.Center);
    }

    [Fact]
    public void PlacementRejectsNonAxisAlignedSupportNormals()
    {
        var target = new BlockInstanceGeometry(Vector3.Zero, BlockDimensions.Unit, Quaternion.Identity);
        Assert.False(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, Vector3.Zero, Vector3.Normalize(new Vector3(1f, 1f, 0f)),
            BlockDimensions.Unit, NoSnap, out _));
    }

    [Fact]
    public void PlacementRejectsHitPointsOutsideSupportFace()
    {
        var target = new BlockInstanceGeometry(Vector3.Zero,
            new BlockDimensions(new Vector3(1f, 2f, 2f)), Quaternion.Identity);
        Assert.False(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, new Vector3(0.5f, 1.1f, 0f), Vector3.UnitX,
            BlockDimensions.Unit, NoSnap, out _));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-0.25f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void PlacementRejectsInvalidGridSize(float gridSize)
    {
        var target = new BlockInstanceGeometry(Vector3.Zero, BlockDimensions.Unit, Quaternion.Identity);
        var settings = new SpatialBlockPlacementSettings(SpatialBlockSnapMode.Local, gridSize);
        Assert.False(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, new Vector3(0.5f, 0f, 0f), Vector3.UnitX,
            BlockDimensions.Unit, settings, out _));
    }

    [Fact]
    public void PlacementRejectsUnknownSnapMode()
    {
        var target = new BlockInstanceGeometry(Vector3.Zero, BlockDimensions.Unit, Quaternion.Identity);
        var settings = new SpatialBlockPlacementSettings((SpatialBlockSnapMode)99, 0.25f);
        Assert.False(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, new Vector3(0.5f, 0f, 0f), Vector3.UnitX,
            BlockDimensions.Unit, settings, out _));
    }
}
