using GameShared.World;
using Xunit;

namespace Starforge.Tests;

public sealed class SectorTransitionTests
{
    [Fact]
    public void Hyperjump_AllowsAdjacentGalaxyMapPosition()
    {
        Assert.True(SectorTransitionRules.CanHyperjump(
            new SectorCoordinates(0, 0, 0),
            new SectorCoordinates(1, 0, 0)));
    }

    [Fact]
    public void Hyperjump_AllowsNegativeGalaxyMapPosition()
    {
        Assert.True(SectorTransitionRules.CanHyperjump(
            new SectorCoordinates(-5, 2, 7),
            new SectorCoordinates(-5, 1, 7)));
    }

    [Fact]
    public void Hyperjump_RejectsSameSector()
    {
        var sector = new SectorCoordinates(4, -2, 8);
        Assert.False(SectorTransitionRules.CanHyperjump(sector, sector));
    }

    [Theory]
    [InlineData(1, 1, 0)]
    [InlineData(2, 0, 0)]
    [InlineData(0, 0, 0)]
    [InlineData(-1, -1, -1)]
    public void Hyperjump_RejectsTargetsOutsideDefaultRange(int x, int y, int z)
    {
        Assert.False(SectorTransitionRules.CanHyperjump(
            new SectorCoordinates(0, 0, 0),
            new SectorCoordinates(x, y, z)));
    }

    [Fact]
    public void Hyperjump_UsesConfigurableGalaxyMapRange()
    {
        Assert.True(SectorTransitionRules.CanHyperjump(
            new SectorCoordinates(0, 0, 0),
            new SectorCoordinates(2, -1, 0),
            maximumRange: 3));
        Assert.False(SectorTransitionRules.CanHyperjump(
            new SectorCoordinates(0, 0, 0),
            new SectorCoordinates(2, -1, 0),
            maximumRange: 2));
    }

    [Fact]
    public void Hyperjump_RejectsNonPositiveRange()
    {
        Assert.False(SectorTransitionRules.CanHyperjump(
            new SectorCoordinates(0, 0, 0),
            new SectorCoordinates(1, 0, 0),
            maximumRange: 0));
    }
}
