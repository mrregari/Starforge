using Engine.Structures;
using Engine.World;
using Xunit;

namespace Starforge.Tests;

public sealed class BlockSelectionFilterTests
{
    [Fact]
    public void PrototypeFilterUsesStablePrototypeIdAndIgnoresShape()
    {
        Assert.True(BlockSelectionFilter.Matches(
            "block_hull",
            BlockShapeKind.MirroredWedge,
            "block_hull",
            BlockShapeKind.Box,
            BlockSelectionFilterKind.Prototype));
    }

    [Fact]
    public void PrototypeFilterDoesNotMatchDifferentPrototypeIds()
    {
        Assert.False(BlockSelectionFilter.Matches(
            "block_hull",
            BlockShapeKind.Box,
            "block_engine",
            BlockShapeKind.Box,
            BlockSelectionFilterKind.Prototype));
    }

    [Fact]
    public void ShapeFilterMatchesDifferentPrototypesWithSameEffectiveShape()
    {
        Assert.True(BlockSelectionFilter.Matches(
            "block_hull",
            BlockShapeKind.MirroredWedge,
            "block_engine",
            BlockShapeKind.MirroredWedge,
            BlockSelectionFilterKind.Shape));
    }

    [Fact]
    public void ShapeFilterDoesNotMatchDifferentEffectiveShapes()
    {
        Assert.False(BlockSelectionFilter.Matches(
            "block_hull",
            BlockShapeKind.Wedge,
            "block_engine",
            BlockShapeKind.MirroredWedge,
            BlockSelectionFilterKind.Shape));
    }

    [Fact]
    public void FilterRejectsBlankPrototypeIds()
    {
        Assert.False(BlockSelectionFilter.Matches(
            "",
            BlockShapeKind.Box,
            "block_hull",
            BlockShapeKind.Box,
            BlockSelectionFilterKind.Shape));
    }

    [Fact]
    public void FilterRejectsUnknownFilterKind()
    {
        Assert.False(BlockSelectionFilter.Matches(
            "block_hull",
            BlockShapeKind.Box,
            "block_hull",
            BlockShapeKind.Box,
            (BlockSelectionFilterKind)99));
    }
}
