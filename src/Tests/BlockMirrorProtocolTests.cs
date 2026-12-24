using System.Numerics;
using Engine.Structures;
using GameShared.Networking;
using Xunit;

namespace Starforge.Tests;

public sealed class BlockMirrorProtocolTests
{
    [Fact]
    public void MixedGroupMirrorCommandAcceptsShipLocalPlane()
    {
        var command = new ClientMirrorBlockGroupCommand(
            NetworkMessageTypes.MirrorBlockGroup,
            11,
            [4, 17, 18],
            Vector3.Normalize(new Vector3(1f, 2f, -0.5f)),
            0.25f);

        Assert.True(command.IsValid);
    }

    [Fact]
    public void MirrorCommandRejectsEmptyOversizedAndDuplicateSelections()
    {
        var empty = new ClientMirrorBlockGroupCommand(
            NetworkMessageTypes.MirrorBlockGroup, 12, [], Vector3.UnitX, 0f);
        var oversized = new ClientMirrorBlockGroupCommand(
            NetworkMessageTypes.MirrorBlockGroup, 13,
            Enumerable.Range(1, BlockStructure.MaximumBatchPlacementCount + 1).Select(x => (long)x).ToArray(),
            Vector3.UnitX, 0f);
        var duplicate = new ClientMirrorBlockGroupCommand(
            NetworkMessageTypes.MirrorBlockGroup, 14, [4, 4], Vector3.UnitX, 0f);

        Assert.False(empty.IsValid);
        Assert.False(oversized.IsValid);
        Assert.False(duplicate.IsValid);
    }

    [Fact]
    public void MirrorCommandRejectsInvalidIdsAndPlane()
    {
        var invalidId = new ClientMirrorBlockGroupCommand(
            NetworkMessageTypes.MirrorBlockGroup, 15, [0], Vector3.UnitX, 0f);
        var zeroNormal = new ClientMirrorBlockGroupCommand(
            NetworkMessageTypes.MirrorBlockGroup, 16, [4], Vector3.Zero, 0f);
        var nonFiniteNormal = new ClientMirrorBlockGroupCommand(
            NetworkMessageTypes.MirrorBlockGroup, 17, [4], new Vector3(float.NaN, 0f, 0f), 0f);
        var nonFiniteOffset = new ClientMirrorBlockGroupCommand(
            NetworkMessageTypes.MirrorBlockGroup, 18, [4], Vector3.UnitX, float.NaN);

        Assert.False(invalidId.IsValid);
        Assert.False(zeroNormal.IsValid);
        Assert.False(nonFiniteNormal.IsValid);
        Assert.False(nonFiniteOffset.IsValid);
    }

    [Fact]
    public void MirrorCommandRejectsInvalidTypeAndRequestId()
    {
        var wrongType = new ClientMirrorBlockGroupCommand(
            NetworkMessageTypes.ReplaceBlockTypes, 19, [4], Vector3.UnitX, 0f);
        var noRequestId = new ClientMirrorBlockGroupCommand(
            NetworkMessageTypes.MirrorBlockGroup, 0, [4], Vector3.UnitX, 0f);

        Assert.False(wrongType.IsValid);
        Assert.False(noRequestId.IsValid);
    }
}
