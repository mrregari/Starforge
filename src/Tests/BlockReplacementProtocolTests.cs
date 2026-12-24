using Engine.Structures;
using GameShared.Networking;
using Xunit;

namespace Starforge.Tests;

public sealed class BlockReplacementProtocolTests
{
    [Fact]
    public void MixedLegacyAndSpatialReplacementCommandIsValid()
    {
        var command = new ClientReplaceBlockTypesCommand(
            NetworkMessageTypes.ReplaceBlockTypes,
            RequestId: 12,
            LegacyCells: [new BlockCell(1, 2, 3)],
            SpatialInstanceIds: [17, 18],
            ReplacementBlockId: 4);

        Assert.True(command.IsValid);
    }

    [Fact]
    public void LegacyOnlyAndSpatialOnlyCommandsAreValid()
    {
        var legacyOnly = new ClientReplaceBlockTypesCommand(
            NetworkMessageTypes.ReplaceBlockTypes, 13,
            [new BlockCell(1, 2, 3)], [], 4);
        var spatialOnly = new ClientReplaceBlockTypesCommand(
            NetworkMessageTypes.ReplaceBlockTypes, 14,
            [], [22], 4);

        Assert.True(legacyOnly.IsValid);
        Assert.True(spatialOnly.IsValid);
    }

    [Fact]
    public void ReplacementCommandRejectsEmptyOrOversizedSelection()
    {
        var empty = new ClientReplaceBlockTypesCommand(
            NetworkMessageTypes.ReplaceBlockTypes, 15, [], [], 4);
        var oversized = new ClientReplaceBlockTypesCommand(
            NetworkMessageTypes.ReplaceBlockTypes, 16,
            Enumerable.Range(0, BlockStructure.MaximumBatchPlacementCount + 1)
                .Select(index => new BlockCell(index, 0, 0)).ToArray(),
            [], 4);

        Assert.False(empty.IsValid);
        Assert.False(oversized.IsValid);
    }

    [Fact]
    public void ReplacementCommandRejectsDuplicateCellsAndSpatialIds()
    {
        var duplicateCells = new ClientReplaceBlockTypesCommand(
            NetworkMessageTypes.ReplaceBlockTypes, 17,
            [new BlockCell(1, 2, 3), new BlockCell(1, 2, 3)], [], 4);
        var duplicateSpatial = new ClientReplaceBlockTypesCommand(
            NetworkMessageTypes.ReplaceBlockTypes, 18,
            [], [22, 22], 4);

        Assert.False(duplicateCells.IsValid);
        Assert.False(duplicateSpatial.IsValid);
    }

    [Fact]
    public void ReplacementCommandRejectsInvalidHeaderAndPrototypeId()
    {
        var wrongType = new ClientReplaceBlockTypesCommand(
            NetworkMessageTypes.BatchEditBlocks, 19,
            [new BlockCell(1, 2, 3)], [], 4);
        var noRequestId = new ClientReplaceBlockTypesCommand(
            NetworkMessageTypes.ReplaceBlockTypes, 0,
            [new BlockCell(1, 2, 3)], [], 4);
        var noReplacement = new ClientReplaceBlockTypesCommand(
            NetworkMessageTypes.ReplaceBlockTypes, 20,
            [new BlockCell(1, 2, 3)], [], 0);

        Assert.False(wrongType.IsValid);
        Assert.False(noRequestId.IsValid);
        Assert.False(noReplacement.IsValid);
    }
}
