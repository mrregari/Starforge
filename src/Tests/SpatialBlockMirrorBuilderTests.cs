using System.Numerics;
using Engine.Structures;
using Engine.World;
using Xunit;

namespace Starforge.Tests;

public sealed class SpatialBlockMirrorBuilderTests
{
    [Theory]
    [InlineData(BlockShapeKind.Box, BlockRotationAxis.X)]
    [InlineData(BlockShapeKind.Box, BlockRotationAxis.Y)]
    [InlineData(BlockShapeKind.Box, BlockRotationAxis.Z)]
    [InlineData(BlockShapeKind.Wedge, BlockRotationAxis.X)]
    [InlineData(BlockShapeKind.Wedge, BlockRotationAxis.Y)]
    [InlineData(BlockShapeKind.Wedge, BlockRotationAxis.Z)]
    [InlineData(BlockShapeKind.CornerWedge, BlockRotationAxis.X)]
    [InlineData(BlockShapeKind.CornerWedge, BlockRotationAxis.Y)]
    [InlineData(BlockShapeKind.CornerWedge, BlockRotationAxis.Z)]
    [InlineData(BlockShapeKind.BeveledBox, BlockRotationAxis.X)]
    [InlineData(BlockShapeKind.BeveledBox, BlockRotationAxis.Y)]
    [InlineData(BlockShapeKind.BeveledBox, BlockRotationAxis.Z)]
    [InlineData(BlockShapeKind.MirroredWedge, BlockRotationAxis.X)]
    [InlineData(BlockShapeKind.MirroredWedge, BlockRotationAxis.Y)]
    [InlineData(BlockShapeKind.MirroredWedge, BlockRotationAxis.Z)]
    [InlineData(BlockShapeKind.MirroredCornerWedge, BlockRotationAxis.X)]
    [InlineData(BlockShapeKind.MirroredCornerWedge, BlockRotationAxis.Y)]
    [InlineData(BlockShapeKind.MirroredCornerWedge, BlockRotationAxis.Z)]
    public void MirrorReflectsAllConvexVerticesAcrossShipLocalPlane(
        BlockShapeKind sourceShape,
        BlockRotationAxis axis)
    {
        var geometry = new BlockInstanceGeometry(
            new Vector3(1.25f, -2.5f, 0.75f),
            new BlockDimensions(new Vector3(2f, 0.75f, 1.25f)),
            Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.37f, -0.61f, 0.28f)));
        var source = new SpatialBlockPlacement(17, geometry, sourceShape);
        const float planeCoordinate = -0.4f;

        Assert.True(SpatialBlockMirrorBuilder.TryCreateMirror(
            source, sourceShape, axis, planeCoordinate, out SpatialBlockPlacement mirrored));

        BlockShapeKind expectedShape = SpatialBlockMirrorBuilder.GetMirroredShape(sourceShape);
        BlockShapeKind actualShape = mirrored.ShapeOverride ?? sourceShape;
        Assert.Equal(expectedShape, actualShape);

        ConvexBlockShape originalConvex = ConvexBlockShapeLibrary.Get(sourceShape);
        ConvexBlockShape mirroredConvex = ConvexBlockShapeLibrary.Get(expectedShape);
        Vector3 dimensions = geometry.Dimensions.Value;
        Vector3[] reflectedSourceVertices = originalConvex.Vertices
            .Select(vertex => Reflect(
                geometry.ToStructurePoint(vertex * dimensions),
                axis,
                planeCoordinate))
            .ToArray();
        Vector3[] mirroredWorldVertices = mirroredConvex.Vertices
            .Select(vertex => mirrored.Geometry.ToStructurePoint(vertex * dimensions))
            .ToArray();

        Assert.Equal(reflectedSourceVertices.Length, mirroredWorldVertices.Length);
        foreach (Vector3 expected in reflectedSourceVertices)
        {
            float nearestDistance = mirroredWorldVertices
                .Min(actual => Vector3.Distance(actual, expected));
            Assert.InRange(nearestDistance, 0f, 1e-4f);
        }

        Assert.Equal(originalConvex.NormalizedVolume, mirroredConvex.NormalizedVolume, 6);
    }

    [Fact]
    public void MirrorReflectsVerticesAcrossArbitraryShipLocalPlane()
    {
        var geometry = new BlockInstanceGeometry(
            new Vector3(1.25f, -2.5f, 0.75f),
            new BlockDimensions(new Vector3(2f, 0.75f, 1.25f)),
            Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.37f, -0.61f, 0.28f)));
        var source = new SpatialBlockPlacement(17, geometry, BlockShapeKind.CornerWedge);
        Vector3 normal = Vector3.Normalize(new Vector3(1f, 2f, -0.75f));
        const float planeOffset = 0.35f;

        Assert.True(SpatialBlockMirrorBuilder.TryCreateMirror(
            source, BlockShapeKind.CornerWedge, normal * 3f, planeOffset,
            out SpatialBlockPlacement mirrored));

        BlockShapeKind mirroredShape = SpatialBlockMirrorBuilder.GetMirroredShape(BlockShapeKind.CornerWedge);
        ConvexBlockShape originalConvex = ConvexBlockShapeLibrary.Get(BlockShapeKind.CornerWedge);
        ConvexBlockShape mirroredConvex = ConvexBlockShapeLibrary.Get(mirroredShape);
        Vector3 dimensions = geometry.Dimensions.Value;
        Vector3[] expectedVertices = originalConvex.Vertices
            .Select(vertex =>
            {
                Vector3 point = geometry.ToStructurePoint(vertex * dimensions);
                return point - 2f * (Vector3.Dot(point, normal) - planeOffset) * normal;
            })
            .ToArray();
        Vector3[] actualVertices = mirroredConvex.Vertices
            .Select(vertex => mirrored.Geometry.ToStructurePoint(vertex * dimensions))
            .ToArray();

        foreach (Vector3 expected in expectedVertices)
        {
            float nearestDistance = actualVertices.Min(actual => Vector3.Distance(actual, expected));
            Assert.InRange(nearestDistance, 0f, 1e-4f);
        }
    }

    [Fact]
    public void ArbitraryMirrorRejectsZeroNormalAndNonFiniteOffset()
    {
        var source = new SpatialBlockPlacement(
            4,
            new BlockInstanceGeometry(Vector3.Zero, BlockDimensions.Unit, Quaternion.Identity));

        Assert.False(SpatialBlockMirrorBuilder.TryCreateMirror(
            source, BlockShapeKind.Box, Vector3.Zero, 0f, out _));
        Assert.False(SpatialBlockMirrorBuilder.TryCreateMirror(
            source, BlockShapeKind.Box, Vector3.UnitX, float.PositiveInfinity, out _));
    }

    [Fact]
    public void MirroringInheritedWedgeStoresExplicitMirroredShapeOverride()
    {
        var source = new SpatialBlockPlacement(
            4,
            new BlockInstanceGeometry(
                new Vector3(2f, 1f, -3f),
                BlockDimensions.Unit,
                Quaternion.Identity));

        Assert.True(SpatialBlockMirrorBuilder.TryCreateMirror(
            source, BlockShapeKind.Wedge, BlockRotationAxis.X, 0f,
            out SpatialBlockPlacement mirrored));

        Assert.Equal(BlockShapeKind.MirroredWedge, mirrored.ShapeOverride);
    }

    [Fact]
    public void MirrorAtPlaneDoesNotDuplicateAlreadySymmetricBoxGeometry()
    {
        var source = new SpatialBlockPlacement(
            4,
            new BlockInstanceGeometry(Vector3.Zero, BlockDimensions.Unit, Quaternion.Identity));

        Assert.True(SpatialBlockMirrorBuilder.TryCreateMirror(
            source, BlockShapeKind.Box, BlockRotationAxis.X, 0f,
            out SpatialBlockPlacement mirrored));

        Assert.True(SpatialBlockMirrorBuilder.HasSameOccupiedGeometry(
            source, BlockShapeKind.Box, mirrored, BlockShapeKind.Box));
    }

    [Fact]
    public void MirroringWedgeProducesItsReflectedHandedness()
    {
        var source = new SpatialBlockPlacement(
            4,
            new BlockInstanceGeometry(Vector3.Zero, BlockDimensions.Unit, Quaternion.Identity));

        Assert.True(SpatialBlockMirrorBuilder.TryCreateMirror(
            source, BlockShapeKind.Wedge, BlockRotationAxis.X, 0f,
            out SpatialBlockPlacement mirrored));

        Assert.False(SpatialBlockMirrorBuilder.HasSameOccupiedGeometry(
            source, BlockShapeKind.Wedge, mirrored, BlockShapeKind.MirroredWedge));
    }

    [Fact]
    public void MirrorRejectsNonFinitePlaneCoordinate()
    {
        var source = new SpatialBlockPlacement(
            4,
            new BlockInstanceGeometry(Vector3.Zero, BlockDimensions.Unit, Quaternion.Identity));

        Assert.False(SpatialBlockMirrorBuilder.TryCreateMirror(
            source, BlockShapeKind.Box, BlockRotationAxis.X, float.NaN, out _));
    }

    [Fact]
    public void MirrorRejectsUnknownAxis()
    {
        var source = new SpatialBlockPlacement(
            4,
            new BlockInstanceGeometry(Vector3.Zero, BlockDimensions.Unit, Quaternion.Identity));

        Assert.False(SpatialBlockMirrorBuilder.TryCreateMirror(
            source, BlockShapeKind.Box, (BlockRotationAxis)99, 0f, out _));
    }

    private static Vector3 Reflect(Vector3 value, BlockRotationAxis axis, float planeCoordinate)
    {
        switch (axis)
        {
            case BlockRotationAxis.X:
                value.X = 2f * planeCoordinate - value.X;
                break;
            case BlockRotationAxis.Y:
                value.Y = 2f * planeCoordinate - value.Y;
                break;
            case BlockRotationAxis.Z:
                value.Z = 2f * planeCoordinate - value.Z;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(axis));
        }

        return value;
    }
}
