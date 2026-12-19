using System.Numerics;
using Engine.Structures;
using Engine.World;
using Xunit;

namespace Starforge.Tests;

public sealed class SpatialBlockPlacementBuilderTests
{
    [Fact]
    public void PlacementSnapsToNearestSizeAlignedTileOnSupportFace()
    {
        var target = new BlockInstanceGeometry(
            Vector3.Zero,
            new BlockDimensions(new Vector3(1f, 2f, 2f)),
            Quaternion.Identity);
        Vector3 hit = new(0.5f, 0.8f, -0.3f);

        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, hit, Vector3.UnitX,
            new BlockDimensions(Vector3.One), out SpatialBlockPlacement placement));

        Assert.Equal(new Vector3(1f, 0.5f, -0.5f), placement.Geometry.Center);
        Assert.Equal(Vector3.One, placement.Geometry.Dimensions.Value);
        Assert.Equal(Quaternion.Identity, placement.Geometry.Orientation);
    }

    [Fact]
    public void PlacementInheritsRotatedSupportOrientationAndStaysFaceToFace()
    {
        Quaternion orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);
        var target = new BlockInstanceGeometry(
            new Vector3(2f, 1f, -3f),
            new BlockDimensions(new Vector3(1f, 2f, 1f)),
            orientation);
        Vector3 localHit = new(0.5f, 0.6f, 0.1f);
        Vector3 hit = target.Center + Vector3.Transform(localHit, orientation);
        Vector3 normal = Vector3.Transform(Vector3.UnitX, orientation);

        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, hit, normal,
            new BlockDimensions(new Vector3(0.5f, 1f, 1f)),
            out SpatialBlockPlacement placement));

        Assert.InRange(
            MathF.Abs(Quaternion.Dot(orientation, placement.Geometry.Orientation)),
            0.99999f,
            1f);
        Vector3 childLocalCenter = Vector3.Transform(
            placement.Geometry.Center - target.Center,
            Quaternion.Inverse(orientation));
        Assert.Equal(0.75f, childLocalCenter.X, 5);
        Assert.Equal(0.5f, childLocalCenter.Y, 5);
        Assert.Equal(0f, childLocalCenter.Z, 5);
    }

    [Fact]
    public void PlacementCanReuseSupportDimensionsForStandardizedBlocks()
    {
        var target = new BlockInstanceGeometry(
            new Vector3(4f, -2f, 1f),
            new BlockDimensions(new Vector3(2f, 0.5f, 1.5f)),
            Quaternion.Identity);

        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1,
            target,
            new Vector3(5f, -2f, 1f),
            Vector3.UnitX,
            target.Dimensions,
            out SpatialBlockPlacement placement));

        Assert.Equal(target.Dimensions, placement.Geometry.Dimensions);
        Assert.Equal(new Vector3(6f, -2f, 1f), placement.Geometry.Center);
    }

    [Fact]
    public void PlacementRejectsNonAxisAlignedSupportNormals()
    {
        var target = new BlockInstanceGeometry(
            Vector3.Zero, BlockDimensions.Unit, Quaternion.Identity);

        Assert.False(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, Vector3.Zero, Vector3.Normalize(new Vector3(1f, 1f, 0f)),
            BlockDimensions.Unit, out _));
    }
    [Fact]
    public void UnevenSupportFaceCentersEqualSizeSlotsInsteadOfClampingIntoOverlap()
    {
        var target = new BlockInstanceGeometry(
            Vector3.Zero,
            new BlockDimensions(new Vector3(1f, 2f, 2f)),
            Quaternion.Identity);
        var dimensions = new BlockDimensions(new Vector3(1f, 0.7f, 0.7f));

        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, new Vector3(0.5f, 0.95f, 0.95f), Vector3.UnitX,
            dimensions, out SpatialBlockPlacement positiveCorner));
        Assert.True(SpatialBlockPlacementBuilder.TryCreateOnFace(
            1, target, new Vector3(0.5f, -0.95f, -0.95f), Vector3.UnitX,
            dimensions, out SpatialBlockPlacement negativeCorner));

        Assert.Equal(new Vector3(1f, 0.35f, 0.35f), positiveCorner.Geometry.Center);
        Assert.Equal(new Vector3(1f, -0.35f, -0.35f), negativeCorner.Geometry.Center);
        Assert.Equal(0.7f, Vector3.Distance(
            positiveCorner.Geometry.Center, negativeCorner.Geometry.Center) / MathF.Sqrt(2f), 5);
    }

}
