using Engine.Structures;
using GameShared.Content;
using GameShared.Networking;
using Xunit;

namespace Starforge.Tests;

public sealed class RemoteShipGeometrySynchronizerTests
{
    private readonly BlockRegistry _registry = ContentLoader.Load().Blocks;

    private RemoteShipState CreateSnapshot(long revision = 4)
    {
        ushort hullId = _registry.Get("block_hull").Id;
        ushort health = _registry.Find(hullId)!.MaxHealth;
        return new RemoteShipState(
            EntityId: 42,
            SizeX: 3,
            SizeY: 3,
            SizeZ: 3,
            Blocks:
            [
                new BlockState(0, 1, 1, hullId, health),
                new BlockState(1, 1, 1, hullId, health)
            ],
            SpatialBlocks:
            [
                CreateSpatial(11, hullId, health, centerX: 0.5f),
                CreateSpatial(13, hullId, health, centerX: 2.5f)
            ],
            GeometryRevision: revision);
    }

    private static SpatialBlockState CreateSpatial(
        long instanceId,
        ushort blockId,
        ushort health,
        float centerX) =>
        new(
            instanceId,
            blockId,
            health,
            centerX, 0.5f, 0.5f,
            1f, 1f, 1f,
            0f, 0f, 0f, 1f);

    [Fact]
    public void SnapshotValidation_AcceptsLegacyAndSpatialGeometry()
    {
        Assert.True(RemoteShipGeometrySynchronizer.IsValidSnapshot(CreateSnapshot(), _registry));
    }

    [Fact]
    public void Delta_AppliesLegacyAndSpatialChangesAsOneRevision()
    {
        RemoteShipState original = CreateSnapshot();
        ushort hullId = _registry.Get("block_hull").Id;
        ushort maximumHealth = _registry.Find(hullId)!.MaxHealth;
        var delta = new RemoteShipGeometryDelta(
            EntityId: original.EntityId,
            BaseGeometryRevision: original.GeometryRevision,
            GeometryRevision: 7,
            BlockChanges:
            [
                new BlockState(0, 1, 1, 0, 0),
                new BlockState(1, 1, 1, hullId, (ushort)(maximumHealth - 5)),
                new BlockState(2, 1, 1, hullId, maximumHealth)
            ],
            SpatialBlockChanges:
            [
                CreateSpatial(11, hullId, maximumHealth, centerX: 1.5f),
                CreateSpatial(12, hullId, maximumHealth, centerX: 3.5f)
            ],
            RemovedSpatialBlockIds: [13]);

        RemoteShipGeometryApplyStatus status = RemoteShipGeometrySynchronizer.TryApplyDelta(
            original, delta, _registry, out RemoteShipState? updated);

        Assert.Equal(RemoteShipGeometryApplyStatus.Applied, status);
        RemoteShipState applied = Assert.IsType<RemoteShipState>(updated);
        Assert.Equal(7, applied.GeometryRevision);
        Assert.Equal(2, applied.Blocks.Length);
        Assert.DoesNotContain(applied.Blocks, block => block.X == 0 && block.Y == 1 && block.Z == 1);
        Assert.Contains(applied.Blocks, block =>
            block.X == 1 && block.Y == 1 && block.Z == 1 && block.Health == maximumHealth - 5);
        Assert.Contains(applied.Blocks, block => block.X == 2 && block.Y == 1 && block.Z == 1);
        SpatialBlockState[] appliedSpatial = applied.SpatialBlocks!;
        Assert.Equal(new long[] { 11, 12 }, appliedSpatial.Select(block => block.InstanceId).ToArray());
        Assert.Equal(1.5f, appliedSpatial[0].CenterX);
        Assert.Equal(4L, original.GeometryRevision);
        Assert.Equal(2, original.Blocks.Length);
        Assert.Equal(2, original.SpatialBlocks!.Length);
    }

    [Fact]
    public void Delta_RejectsMissingBaselineAndRevisionMismatch()
    {
        RemoteShipGeometryDelta delta = new(
            42, 4, 5, [], [], []);

        Assert.Equal(
            RemoteShipGeometryApplyStatus.MissingBaseline,
            RemoteShipGeometrySynchronizer.TryApplyDelta(null, delta, _registry, out RemoteShipState? missing));
        Assert.Null(missing);

        Assert.Equal(
            RemoteShipGeometryApplyStatus.RevisionMismatch,
            RemoteShipGeometrySynchronizer.TryApplyDelta(CreateSnapshot(revision: 3), delta, _registry, out RemoteShipState? mismatched));
        Assert.Null(mismatched);
    }

    [Fact]
    public void InvalidDelta_DoesNotPartiallyMutateCurrentSnapshot()
    {
        RemoteShipState original = CreateSnapshot();
        ushort hullId = _registry.Get("block_hull").Id;
        ushort maximumHealth = _registry.Find(hullId)!.MaxHealth;
        var invalid = new RemoteShipGeometryDelta(
            42,
            original.GeometryRevision,
            original.GeometryRevision + 1,
            [
                new BlockState(1, 1, 1, hullId, (ushort)(maximumHealth - 1)),
                new BlockState(99, 1, 1, hullId, maximumHealth)
            ],
            [],
            []);

        RemoteShipGeometryApplyStatus status = RemoteShipGeometrySynchronizer.TryApplyDelta(
            original, invalid, _registry, out RemoteShipState? updated);

        Assert.Equal(RemoteShipGeometryApplyStatus.InvalidDelta, status);
        Assert.Null(updated);
        Assert.Equal(maximumHealth, Assert.Single(original.Blocks, block => block.X == 1).Health);
        Assert.Equal(4, original.GeometryRevision);
    }

    [Fact]
    public void SnapshotValidation_RejectsDuplicateCellsAndUnknownBlocks()
    {
        RemoteShipState original = CreateSnapshot();
        RemoteShipState duplicate = original with
        {
            Blocks = [original.Blocks[0], original.Blocks[0]]
        };
        RemoteShipState unknown = original with
        {
            Blocks = [new BlockState(0, 1, 1, ushort.MaxValue, 10)]
        };

        Assert.False(RemoteShipGeometrySynchronizer.IsValidSnapshot(duplicate, _registry));
        Assert.False(RemoteShipGeometrySynchronizer.IsValidSnapshot(unknown, _registry));
    }
}
