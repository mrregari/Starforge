using System.Numerics;
using GameShared.World;
using Xunit;

namespace Starforge.Tests;

public sealed class SectorTransitionTests
{
    [Fact]
    public void TransitionToAdjacentSector_PreservesLocalPosition()
    {
        var current = new SectorCoordinates(0, 0, 0);
        var target = new SectorCoordinates(1, 0, 0);
        var position = new Vector3(125.5f, 64f, 900f);

        bool accepted = SectorTransitionRules.TryCalculateDestination(
            position, current, target, out Vector3 destination);

        Assert.True(accepted);
        Assert.Equal(new Vector3(1149.5f, 64f, 900f), destination);
        Assert.Equal(target, SectorCoordinates.FromWorldPosition(destination));
    }

    [Fact]
    public void TransitionToNegativeAdjacentSector_PreservesLocalPosition()
    {
        var current = new SectorCoordinates(0, -1, 0);
        var target = new SectorCoordinates(-1, -1, 0);
        var position = new Vector3(10f, -900f, 512f);

        bool accepted = SectorTransitionRules.TryCalculateDestination(
            position, current, target, out Vector3 destination);

        Assert.True(accepted);
        Assert.Equal(new Vector3(-1014f, -900f, 512f), destination);
        Assert.Equal(target, SectorCoordinates.FromWorldPosition(destination));
    }

    [Theory]
    [InlineData(1, 1, 0)]
    [InlineData(2, 0, 0)]
    [InlineData(0, 0, 0)]
    [InlineData(-1, -1, -1)]
    public void TransitionRejectsNonAdjacentTargets(int x, int y, int z)
    {
        bool accepted = SectorTransitionRules.TryCalculateDestination(
            Vector3.Zero,
            new SectorCoordinates(0, 0, 0),
            new SectorCoordinates(x, y, z),
            out _);

        Assert.False(accepted);
    }

    [Fact]
    public void TransitionRejectsPositionOutsideDeclaredCurrentSector()
    {
        bool accepted = SectorTransitionRules.TryCalculateDestination(
            new Vector3(1024f, 0f, 0f),
            new SectorCoordinates(0, 0, 0),
            new SectorCoordinates(1, 0, 0),
            out _);

        Assert.False(accepted);
    }

    [Fact]
    public void TransitionRejectsNonFinitePosition()
    {
        bool accepted = SectorTransitionRules.TryCalculateDestination(
            new Vector3(float.NaN, 0f, 0f),
            new SectorCoordinates(0, 0, 0),
            new SectorCoordinates(1, 0, 0),
            out _);

        Assert.False(accepted);
    }
}
