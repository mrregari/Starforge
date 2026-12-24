using Engine.Structures;
using GameShared.Networking;
using Xunit;

namespace Starforge.Tests;

public sealed class BlockMirrorProtocolTests
{
    [Fact]
    public void MixedLegacyAndSpatialMirrorCommandAcceptsArbitraryPlane()
    {
        var command = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks,
            RequestId: 31,
            LegacyCells: [new BlockCell(4, 5, 4)],
            SpatialInstanceIds: [17, 18],
            PlaneNormalX: 1f,
            PlaneNormalY: 2f,
            PlaneNormalZ: -1f,
            PlaneOffset: 0.25f);

        Assert.True(command.IsValid);
    }

    [Fact]
    public void MirrorCommandRoundTripsPlaneNormalThroughJsonScalarFields()
    {
        var command = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks,
            RequestId: 46,
            LegacyCells: [new BlockCell(4, 5, 4)],
            SpatialInstanceIds: [17],
            PlaneNormalX: 1f,
            PlaneNormalY: 2f,
            PlaneNormalZ: -1f,
            PlaneOffset: 0.75f);
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);

        string json = System.Text.Json.JsonSerializer.Serialize(command, options);
        ClientBlockMirrorCommand? restored =
            System.Text.Json.JsonSerializer.Deserialize<ClientBlockMirrorCommand>(json, options);

        Assert.NotNull(restored);
        Assert.True(restored.IsValid);
        Assert.Equal(1f, restored.PlaneNormalX);
        Assert.Equal(2f, restored.PlaneNormalY);
        Assert.Equal(-1f, restored.PlaneNormalZ);
        Assert.Equal(0.75f, restored.PlaneOffset);
    }

    [Fact]
    public void LegacyOnlyAndSpatialOnlyMirrorCommandsAreValid()
    {
        var legacyOnly = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks, 32,
            [new BlockCell(1, 2, 3)], [],
            1f, 0f, 0f, 0f);
        var spatialOnly = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks, 33,
            [], [22],
            0f, 0f, 1f, -1.5f);

        Assert.True(legacyOnly.IsValid);
        Assert.True(spatialOnly.IsValid);
    }

    [Fact]
    public void MirrorCommandRejectsEmptyOrOversizedSelection()
    {
        var empty = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks, 34, [], [],
            1f, 0f, 0f, 0f);
        var oversized = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks, 35,
            Enumerable.Range(0, BlockStructure.MaximumBatchPlacementCount + 1)
                .Select(index => new BlockCell(index, 0, 0)).ToArray(),
            [], 1f, 0f, 0f, 0f);

        Assert.False(empty.IsValid);
        Assert.False(oversized.IsValid);
    }

    [Fact]
    public void MirrorCommandRejectsDuplicateCellsAndInstanceIds()
    {
        var duplicateCells = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks, 36,
            [new BlockCell(1, 2, 3), new BlockCell(1, 2, 3)],
            [], 1f, 0f, 0f, 0f);
        var duplicateIds = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks, 37,
            [], [22, 22], 0f, 1f, 0f, 0f);

        Assert.False(duplicateCells.IsValid);
        Assert.False(duplicateIds.IsValid);
    }

    [Fact]
    public void MirrorCommandRejectsInvalidHeaderAndPlane()
    {
        var wrongType = new ClientBlockMirrorCommand(
            NetworkMessageTypes.ReplaceBlockTypes, 38,
            [new BlockCell(1, 2, 3)], [],
            1f, 0f, 0f, 0f);
        var noRequestId = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks, 0,
            [new BlockCell(1, 2, 3)], [],
            1f, 0f, 0f, 0f);
        var zeroNormal = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks, 39,
            [new BlockCell(1, 2, 3)], [],
            0f, 0f, 0f, 0f);
        var nonFiniteNormal = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks, 40,
            [new BlockCell(1, 2, 3)], [],
            float.NaN, 0f, 0f, 0f);
        var overflowingNormal = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks, 41,
            [new BlockCell(1, 2, 3)], [],
            float.MaxValue, float.MaxValue, 0f, 0f);
        var nonFiniteOffset = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks, 42,
            [new BlockCell(1, 2, 3)], [],
            1f, 0f, 0f, float.PositiveInfinity);
        var excessiveOffset = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks, 43,
            [new BlockCell(1, 2, 3)], [],
            1f, 0f, 0f, 1_000_001f);

        Assert.False(wrongType.IsValid);
        Assert.False(noRequestId.IsValid);
        Assert.False(zeroNormal.IsValid);
        Assert.False(nonFiniteNormal.IsValid);
        Assert.False(overflowingNormal.IsValid);
        Assert.False(nonFiniteOffset.IsValid);
        Assert.False(excessiveOffset.IsValid);
    }

    [Fact]
    public void MirrorCommandRejectsNonPositiveSpatialIds()
    {
        var zero = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks, 44,
            [], [0], 0f, 0f, 1f, 0f);
        var negative = new ClientBlockMirrorCommand(
            NetworkMessageTypes.MirrorBlocks, 45,
            [], [-1], 0f, 0f, 1f, 0f);

        Assert.False(zero.IsValid);
        Assert.False(negative.IsValid);
    }
}
