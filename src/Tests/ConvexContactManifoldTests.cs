using System.Numerics;
using Engine.World;
using Xunit;

namespace Starforge.Tests;

public sealed class ConvexContactManifoldTests
{
    [Fact]
    public void FaceToFaceBoxContactProducesFourDistinctPoints()
    {
        ConvexBlockShape box = ConvexBlockShapeLibrary.Get(BlockShapeKind.Box);
        var first = new BlockInstanceGeometry(
            Vector3.Zero,
            new BlockDimensions(new Vector3(2f)),
            Quaternion.Identity);
        var second = new BlockInstanceGeometry(
            new Vector3(1.5f, 0f, 0f),
            new BlockDimensions(new Vector3(2f)),
            Quaternion.Identity);

        bool hit = ConvexBlockCollision.TryGetContactManifold(
            box, first, box, second,
            out Vector3 normal,
            out float penetration,
            out Vector3[] points);

        Assert.True(hit);
        Assert.InRange(Vector3.Distance(normal, -Vector3.UnitX), 0f, 1e-4f);
        Assert.Equal(0.5f, penetration, 4);
        Assert.Equal(4, points.Length);
        Assert.Equal(4, points.Distinct().Count());
        Assert.All(points, point => Assert.InRange(point.X, 0.999f, 1.001f));
        Assert.Contains(points, point => point.Y < -0.99f && point.Z < -0.99f);
        Assert.Contains(points, point => point.Y < -0.99f && point.Z > 0.99f);
        Assert.Contains(points, point => point.Y > 0.99f && point.Z < -0.99f);
        Assert.Contains(points, point => point.Y > 0.99f && point.Z > 0.99f);
    }

    [Fact]
    public void CornerContactProducesFiniteBoundedPoints()
    {
        ConvexBlockShape box = ConvexBlockShapeLibrary.Get(BlockShapeKind.Box);
        var first = new BlockInstanceGeometry(
            Vector3.Zero,
            new BlockDimensions(new Vector3(2f)),
            Quaternion.Identity);
        var second = new BlockInstanceGeometry(
            new Vector3(1.5f, 1.5f, 0f),
            new BlockDimensions(new Vector3(2f)),
            Quaternion.Identity);

        bool hit = ConvexBlockCollision.TryGetContactManifold(
            box, first, box, second,
            out _,
            out _,
            out Vector3[] points);

        Assert.True(hit);
        Assert.InRange(points.Length, 1, 4);
        Assert.All(points, point => Assert.True(
            float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z)));
    }
}
