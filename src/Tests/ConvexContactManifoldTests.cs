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
    public void ReusableWorkspaceBuildsManifoldsWithoutAllocationsAfterWarmup()
    {
        ConvexBlockShape box = ConvexBlockShapeLibrary.Get(BlockShapeKind.Box);
        var first = new BlockInstanceGeometry(
            Vector3.Zero, new BlockDimensions(new Vector3(2f)), Quaternion.Identity);
        var second = new BlockInstanceGeometry(
            new Vector3(1.5f, 0f, 0f), new BlockDimensions(new Vector3(2f)), Quaternion.Identity);
        var workspace = new ConvexBlockCollision.Workspace();
        Span<Vector3> points = stackalloc Vector3[4];

        for (int i = 0; i < 32; i++)
            Assert.True(ConvexBlockCollision.TryGetContactManifold(
                box, first, box, second, workspace, points, out _, out _, out _));

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        bool allCallsSucceeded = true;
        int finalCount = 0;
        float checksum = 0f;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 128; i++)
        {
            bool hit = ConvexBlockCollision.TryGetContactManifold(
                box, first, box, second, workspace, points,
                out _, out _, out finalCount);
            allCallsSucceeded &= hit;
            for (int pointIndex = 0; pointIndex < finalCount; pointIndex++)
                checksum += points[pointIndex].X + points[pointIndex].Y + points[pointIndex].Z;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allCallsSucceeded);
        Assert.Equal(4, finalCount);
        Assert.True(float.IsFinite(checksum));
        Assert.True(allocated <= 64,
            $"Reusable manifold workspace allocated {allocated} managed bytes across 128 warmed-up calls.");
    }

    [Fact]
    public void ReusableWorkspaceBuildsRotationalSweptPairWithoutAllocationsAfterWarmup()
    {
        ConvexBlockShape box = ConvexBlockShapeLibrary.Get(BlockShapeKind.Box);
        var rotatingBar = new BlockInstanceGeometry(
            Vector3.Zero,
            new BlockDimensions(new Vector3(4f, 0.2f, 0.2f)),
            Quaternion.Identity);
        var rotatingObstacle = new BlockInstanceGeometry(
            new Vector3(1.3f, 1.3f, 0f),
            new BlockDimensions(new Vector3(0.35f, 0.18f, 0.25f)),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.15f));
        Vector3 barAngularDisplacement = Vector3.UnitZ * (MathF.PI * 0.5f);
        Vector3 obstacleAngularDisplacement = Vector3.UnitZ * 0.35f;
        var workspace = new ConvexBlockCollision.Workspace();

        for (int i = 0; i < 32; i++)
        {
            Assert.True(ConvexBlockCollision.TrySweepRotationalPair(
                box, rotatingBar, Vector3.Zero, Vector3.Zero, barAngularDisplacement,
                box, rotatingObstacle, rotatingObstacle.Center, Vector3.Zero, obstacleAngularDisplacement,
                workspace, out _, out _, out _, out _));
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        bool allCallsSucceeded = true;
        float finalTime = 0f;
        float checksum = 0f;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 128; i++)
        {
            bool hit = ConvexBlockCollision.TrySweepRotationalPair(
                box, rotatingBar, Vector3.Zero, Vector3.Zero, barAngularDisplacement,
                box, rotatingObstacle, rotatingObstacle.Center, Vector3.Zero, obstacleAngularDisplacement,
                workspace, out finalTime, out Vector3 normal,
                out BlockInstanceGeometry impactA, out BlockInstanceGeometry impactB);
            allCallsSucceeded &= hit;
            checksum += normal.X + impactA.Center.X + impactB.Center.X;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allCallsSucceeded);
        Assert.InRange(finalTime, 0.2f, 0.8f);
        Assert.True(float.IsFinite(checksum));
        Assert.True(allocated <= 64,
            $"Rotational swept-pair workspace allocated {allocated} managed bytes across " +
            "128 warmed-up calls.");
    }

    [Fact]
    public void ReusableWorkspaceBuildsSingleBodyRotationalSweepWithoutAllocationsAfterWarmup()
    {
        ConvexBlockShape box = ConvexBlockShapeLibrary.Get(BlockShapeKind.Box);
        var rotatingBar = new BlockInstanceGeometry(
            Vector3.Zero,
            new BlockDimensions(new Vector3(4f, 0.2f, 0.2f)),
            Quaternion.Identity);
        var obstacle = new BlockInstanceGeometry(
            new Vector3(1.3f, 1.3f, 0f),
            new BlockDimensions(new Vector3(0.2f)),
            Quaternion.Identity);
        Vector3 angularDisplacement = Vector3.UnitZ * (MathF.PI * 0.5f);
        var workspace = new ConvexBlockCollision.Workspace();

        for (int i = 0; i < 32; i++)
        {
            Assert.True(ConvexBlockCollision.TrySweepRotational(
                box, rotatingBar, Vector3.Zero, Vector3.Zero, angularDisplacement,
                box, obstacle, workspace, out _, out _));
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        bool allCallsSucceeded = true;
        float finalTime = 0f;
        float checksum = 0f;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 128; i++)
        {
            bool hit = ConvexBlockCollision.TrySweepRotational(
                box, rotatingBar, Vector3.Zero, Vector3.Zero, angularDisplacement,
                box, obstacle, workspace, out finalTime, out Vector3 normal);
            allCallsSucceeded &= hit;
            checksum += normal.X + finalTime;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allCallsSucceeded);
        Assert.InRange(finalTime, 0.2f, 0.8f);
        Assert.True(float.IsFinite(checksum));
        Assert.True(allocated <= 64,
            $"Single-body rotational sweep allocated {allocated} managed bytes across " +
            "128 warmed-up calls.");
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
