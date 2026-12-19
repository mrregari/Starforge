using System.Numerics;
using Engine.World;
using Xunit;

namespace Starforge.Tests;

public sealed class SpatialBlockWorldTests
{
    private static SpatialBlock CreateBlock(long id, Vector3 center, Vector3 size, Quaternion? rotation = null)
    {
        return new SpatialBlock(
            id,
            new Block(1, 100),
            new BlockInstanceGeometry(
                center,
                new BlockDimensions(size),
                rotation ?? Quaternion.Identity));
    }

    [Fact]
    public void StoresSmallAndMultiMeterBlocksInTheSameSpatialWorld()
    {
        var world = new SpatialBlockWorld();

        Assert.True(world.TryAdd(CreateBlock(1, new Vector3(0f, 0f, 0f), new Vector3(0.01f))));
        Assert.True(world.TryAdd(CreateBlock(2, new Vector3(4f, 0f, 0f), new Vector3(1f, 2f, 0.25f))));
        Assert.True(world.TryAdd(CreateBlock(3, new Vector3(-10f, 0f, 0f), new Vector3(8f, 0.5f, 0.5f))));

        Assert.Equal(3, world.Count);
        Assert.True(world.TryGet(1, out SpatialBlock tiny));
        Assert.Equal(new Vector3(0.01f), tiny.Geometry.Dimensions.Value);
        Assert.True(world.TryGet(2, out SpatialBlock panel));
        Assert.Equal(new Vector3(1f, 2f, 0.25f), panel.Geometry.Dimensions.Value);
        Assert.Equal(new long[] { 1, 2, 3 }, world.GetAll().Select(block => block.InstanceId));
    }

    [Fact]
    public void AllowsTouchingFacesButRejectsVolumetricOverlap()
    {
        var world = new SpatialBlockWorld();

        Assert.True(world.TryAdd(CreateBlock(1, Vector3.Zero, new Vector3(0.25f))));
        Assert.True(world.TryAdd(CreateBlock(2, new Vector3(0.25f, 0f, 0f), new Vector3(0.25f))));
        Assert.False(world.TryAdd(CreateBlock(3, new Vector3(0.1f, 0f, 0f), new Vector3(0.25f))));

        Assert.Equal(2, world.Count);
        Assert.Empty(world.QueryIntersecting(
            new BlockInstanceGeometry(new Vector3(0.125f, 0.3f, 0f),
                new BlockDimensions(new Vector3(0.25f)), Quaternion.Identity)));

        IReadOnlyList<SpatialBlock> overlaps = world.QueryIntersecting(
            new BlockInstanceGeometry(new Vector3(0.1f, 0f, 0f),
                new BlockDimensions(new Vector3(0.25f)), Quaternion.Identity));
        Assert.Equal(new long[] { 1, 2 }, overlaps.Select(block => block.InstanceId));
    }

    [Fact]
    public void ConvexNarrowphaseRejectsOverlappingObbEnvelopesWithoutShapeVolumeOverlap()
    {
        ConvexBlockShape wedge = ConvexBlockShapeLibrary.Get(BlockShapeKind.Wedge);
        var world = new SpatialBlockWorld(shapeResolver: _ => wedge);
        SpatialBlock first = CreateBlock(1, Vector3.Zero, Vector3.One) with
        {
            Block = new Block(2, 100)
        };
        SpatialBlock second = CreateBlock(2, new Vector3(0.5f, 0.5f, 0f), Vector3.One) with
        {
            Block = new Block(2, 100)
        };

        Assert.True(first.Geometry.Overlaps(second.Geometry));
        Assert.True(world.TryAdd(first));
        Assert.True(world.TryAdd(second));
        Assert.Empty(world.QueryIntersecting(second));
        Assert.False(world.TouchesFace(first, second));

        // A third wedge shifted only slightly overlaps the first wedge's actual volume.
        SpatialBlock overlapping = CreateBlock(3, new Vector3(0.1f, 0f, 0f), Vector3.One) with
        {
            Block = new Block(2, 100)
        };
        Assert.False(world.TryAdd(overlapping));
    }

    [Fact]
    public void ConvexShapeFacesDetermineRealStructuralContact()
    {
        ConvexBlockShape box = ConvexBlockShapeLibrary.Get(BlockShapeKind.Box);
        ConvexBlockShape wedge = ConvexBlockShapeLibrary.Get(BlockShapeKind.Wedge);
        var world = new SpatialBlockWorld(shapeResolver: blockId =>
            blockId == 2 ? wedge : box);

        SpatialBlock core = CreateBlock(1, Vector3.Zero, Vector3.One);
        SpatialBlock attachedWedge = CreateBlock(2, Vector3.UnitX, Vector3.One) with
        {
            Block = new Block(2, 100)
        };
        Assert.True(world.TryAdd(core));
        Assert.True(world.TryAdd(attachedWedge));
        Assert.True(world.TouchesFace(core, attachedWedge));

        var wedgeWorld = new SpatialBlockWorld(shapeResolver: _ => wedge);
        SpatialBlock wedgeA = CreateBlock(10, Vector3.Zero, Vector3.One) with
        {
            Block = new Block(2, 100)
        };
        SpatialBlock wedgeB = CreateBlock(11, new Vector3(0.5f, 0.5f, 0f), Vector3.One) with
        {
            Block = new Block(2, 100)
        };
        Assert.True(wedgeWorld.TryAdd(wedgeA));
        Assert.True(wedgeWorld.TryAdd(wedgeB));
        Assert.False(wedgeWorld.TouchesFace(wedgeA, wedgeB));
    }

    [Fact]
    public void ConvexPointLookupAndRaycastIgnoreTheEmptyPartOfWedgeObb()
    {
        ConvexBlockShape wedge = ConvexBlockShapeLibrary.Get(BlockShapeKind.Wedge);
        var world = new SpatialBlockWorld(shapeResolver: _ => wedge);
        Assert.True(world.TryAdd(CreateBlock(1, Vector3.Zero, Vector3.One) with
        {
            Block = new Block(2, 100)
        }));

        Assert.True(world.TryGetContainingPoint(new Vector3(-0.25f, -0.25f, 0f), out _));
        Assert.False(world.TryGetContainingPoint(new Vector3(0.25f, 0.25f, 0f), out _));

        Assert.False(world.TryRaycast(
            new Vector3(0.25f, 0.25f, 1f),
            -Vector3.UnitZ,
            2f,
            out _));
        Assert.True(world.TryRaycast(
            new Vector3(-0.25f, -0.25f, 1f),
            -Vector3.UnitZ,
            2f,
            out SpatialBlockRaycastHit hit));
        Assert.Equal(0.5f, hit.Distance, 4);
        Assert.Equal(Vector3.UnitZ, hit.Normal);
    }

    [Fact]
    public void ConvexNarrowphaseRejectsOverlappingObbEnvelopesWithoutShapeVolumeOverlap()
    {
        ConvexBlockShape wedge = ConvexBlockShapeLibrary.Get(BlockShapeKind.Wedge);
        var world = new SpatialBlockWorld(shapeResolver: _ => wedge);
        SpatialBlock first = CreateBlock(1, Vector3.Zero, Vector3.One) with
        {
            Block = new Block(2, 100)
        };
        SpatialBlock second = CreateBlock(2, new Vector3(0.5f, 0.5f, 0f), Vector3.One) with
        {
            Block = new Block(2, 100)
        };

        Assert.True(first.Geometry.Overlaps(second.Geometry));
        Assert.True(world.TryAdd(first));
        Assert.True(world.TryAdd(second));
        Assert.Empty(world.QueryIntersecting(second));
        Assert.False(world.TouchesFace(first, second));
    }

    [Fact]
    public void ConvexShapeFacesDetermineRealStructuralContact()
    {
        ConvexBlockShape box = ConvexBlockShapeLibrary.Get(BlockShapeKind.Box);
        ConvexBlockShape wedge = ConvexBlockShapeLibrary.Get(BlockShapeKind.Wedge);
        var world = new SpatialBlockWorld(shapeResolver: blockId =>
            blockId == 2 ? wedge : box);

        SpatialBlock core = CreateBlock(1, Vector3.Zero, Vector3.One);
        SpatialBlock attachedWedge = CreateBlock(2, Vector3.UnitX, Vector3.One) with
        {
            Block = new Block(2, 100)
        };
        Assert.True(world.TryAdd(core));
        Assert.True(world.TryAdd(attachedWedge));
        Assert.True(world.TouchesFace(core, attachedWedge));

        var wedgeWorld = new SpatialBlockWorld(shapeResolver: _ => wedge);
        SpatialBlock wedgeA = CreateBlock(10, Vector3.Zero, Vector3.One) with
        {
            Block = new Block(2, 100)
        };
        SpatialBlock wedgeB = CreateBlock(11, new Vector3(0.5f, 0.5f, 0f), Vector3.One) with
        {
            Block = new Block(2, 100)
        };
        Assert.True(wedgeWorld.TryAdd(wedgeA));
        Assert.True(wedgeWorld.TryAdd(wedgeB));
        Assert.False(wedgeWorld.TouchesFace(wedgeA, wedgeB));
    }

    [Fact]
    public void ConvexPointLookupAndRaycastIgnoreTheEmptyPartOfWedgeObb()
    {
        ConvexBlockShape wedge = ConvexBlockShapeLibrary.Get(BlockShapeKind.Wedge);
        var world = new SpatialBlockWorld(shapeResolver: _ => wedge);
        Assert.True(world.TryAdd(CreateBlock(1, Vector3.Zero, Vector3.One) with
        {
            Block = new Block(2, 100)
        }));

        Assert.True(world.TryGetContainingPoint(new Vector3(-0.25f, -0.25f, 0f), out _));
        Assert.False(world.TryGetContainingPoint(new Vector3(0.25f, 0.25f, 0f), out _));

        Assert.False(world.TryRaycast(
            new Vector3(0.25f, 0.25f, 1f),
            -Vector3.UnitZ,
            2f,
            out _));
        Assert.True(world.TryRaycast(
            new Vector3(-0.25f, -0.25f, 1f),
            -Vector3.UnitZ,
            2f,
            out SpatialBlockRaycastHit hit));
        Assert.Equal(0.5f, hit.Distance, 4);
        Assert.Equal(Vector3.UnitZ, hit.Normal);
    }

    [Fact]
    public void PointLookupUsesExactGeometryAfterBroadphase()
    {
        var world = new SpatialBlockWorld(cellSize: 1f);

        Assert.True(world.TryAdd(CreateBlock(1, new Vector3(-0.2f, 0f, 0f), new Vector3(0.1f))));
        Assert.True(world.TryAdd(CreateBlock(2, new Vector3(2f, 0f, 0f), new Vector3(0.5f))));

        Assert.True(world.TryGetContainingPoint(new Vector3(-0.2f, 0f, 0f), out SpatialBlock found));
        Assert.Equal(1, found.InstanceId);
        Assert.False(world.TryGetContainingPoint(new Vector3(0.5f, 0f, 0f), out _));
        Assert.False(world.TryGetContainingPoint(new Vector3(float.NaN, 0f, 0f), out _));
    }

    [Fact]
    public void GeometryUpdateIsAtomicWhenNewPositionWouldOverlapAnotherBlock()
    {
        var world = new SpatialBlockWorld();
        Assert.True(world.TryAdd(CreateBlock(1, Vector3.Zero, Vector3.One)));
        Assert.True(world.TryAdd(CreateBlock(2, new Vector3(2f, 0f, 0f), Vector3.One)));

        var invalidPosition = new BlockInstanceGeometry(
            new Vector3(1.25f, 0f, 0f), BlockDimensions.Unit, Quaternion.Identity);
        Assert.False(world.TryUpdateGeometry(1, invalidPosition));
        Assert.True(world.TryGet(1, out SpatialBlock unchanged));
        Assert.Equal(Vector3.Zero, unchanged.Geometry.Center);

        var touchingPosition = new BlockInstanceGeometry(
            new Vector3(1f, 0f, 0f), BlockDimensions.Unit, Quaternion.Identity);
        Assert.True(world.TryUpdateGeometry(1, touchingPosition));
        Assert.Equal(new Vector3(1f, 0f, 0f), world.GetAll()[0].Geometry.Center);
    }

    [Fact]
    public void LargeBlocksUseOverflowListWithoutExpandingThousandsOfCells()
    {
        var world = new SpatialBlockWorld(cellSize: 1f, maximumCellsPerBlock: 64);
        Assert.True(world.TryAdd(CreateBlock(1, Vector3.Zero, new Vector3(20f))));
        Assert.Equal(1, world.OverflowBlockCount);
        Assert.True(world.TryGetContainingPoint(new Vector3(9f, 9f, 9f), out SpatialBlock found));
        Assert.Equal(1, found.InstanceId);

        Assert.False(world.TryAdd(CreateBlock(2, new Vector3(9f, 0f, 0f), new Vector3(0.25f))));
        Assert.Equal(1, world.Count);

        Assert.True(world.TryRemove(1, out _));
        Assert.Equal(0, world.OverflowBlockCount);
        Assert.Equal(0, world.IndexedCellCount);
    }

    [Fact]
    public void RaycastReturnsNearestExactOrientedBlockHit()
    {
        var world = new SpatialBlockWorld();
        Quaternion quarterTurn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f);

        Assert.True(world.TryAdd(CreateBlock(
            20, new Vector3(8f, 0f, 0f), new Vector3(1f, 2f, 0.25f), quarterTurn)));
        Assert.True(world.TryAdd(CreateBlock(
            10, new Vector3(4f, 0f, 0f), new Vector3(1f, 1f, 1f))));

        Assert.True(world.TryRaycast(
            new Vector3(0f, 0f, 0f), Vector3.UnitX, 20f, out SpatialBlockRaycastHit hit));

        Assert.Equal(10, hit.Block.InstanceId);
        Assert.Equal(3.5f, hit.Distance, 4);
        Assert.Equal(-Vector3.UnitX, hit.Normal);
        Assert.Equal(new Vector3(3.5f, 0f, 0f), hit.Position);
    }

    [Fact]
    public void RaycastRejectsInvalidInputAndCanHitFromInside()
    {
        var world = new SpatialBlockWorld();
        Assert.True(world.TryAdd(CreateBlock(1, Vector3.Zero, Vector3.One)));

        Assert.False(world.TryRaycast(Vector3.Zero, Vector3.Zero, 10f, out _));
        Assert.False(world.TryRaycast(Vector3.Zero, Vector3.UnitX, float.NaN, out _));
        Assert.True(world.TryRaycast(Vector3.Zero, Vector3.UnitY, 0f, out SpatialBlockRaycastHit inside));
        Assert.Equal(0f, inside.Distance);
        Assert.Equal(Vector3.Zero, inside.Normal);
    }

    [Fact]
    public void InvalidInstancesAndDuplicateIdsAreRejectedWithoutMutation()
    {
        var world = new SpatialBlockWorld();
        var valid = CreateBlock(1, Vector3.Zero, Vector3.One);

        Assert.False(world.TryAdd(valid with { InstanceId = 0 }));
        Assert.False(world.TryAdd(valid with { Block = Block.Air }));
        Assert.False(world.TryAdd(valid with { Block = new Block(1, 0) }));
        Assert.False(world.TryAdd(valid with { Geometry = default }));
        Assert.True(world.TryAdd(valid));
        Assert.False(world.TryAdd(valid with
        {
            Geometry = new BlockInstanceGeometry(new Vector3(4f, 0f, 0f), BlockDimensions.Unit, Quaternion.Identity)
        }));

        Assert.True(world.TrySetBlock(1, new Block(1, 50)));
        Assert.True(world.TryGet(1, out SpatialBlock updated));
        Assert.Equal((ushort)50, updated.Block.Health);
        Assert.False(world.TrySetBlock(1, Block.Air));
        Assert.False(world.TrySetBlock(1, new Block(1, 0)));
        Assert.Equal(1, world.Count);
    }

    [Fact]
    public void ClearReleasesAllSpatialIndexEntries()
    {
        var world = new SpatialBlockWorld();
        Assert.True(world.TryAdd(CreateBlock(1, Vector3.Zero, Vector3.One)));
        Assert.True(world.TryAdd(CreateBlock(2, new Vector3(100f), new Vector3(30f))));

        world.Clear();

        Assert.Equal(0, world.Count);
        Assert.Equal(0, world.IndexedCellCount);
        Assert.Equal(0, world.OverflowBlockCount);
        Assert.Empty(world.GetAll());
    }
}
