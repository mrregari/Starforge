using System.Numerics;
using Starforge.Client;
using Xunit;

namespace Starforge.Tests;

public sealed class ShipBuilderGizmoMathTests
{
    [Theory]
    [InlineData(0.24f, 0.5f, 0f)]
    [InlineData(0.26f, 0.5f, 0.5f)]
    [InlineData(-0.26f, 0.5f, -0.5f)]
    public void AngleSnapIsSymmetric(float angle, float step, float expected)
    {
        Assert.Equal(expected, ShipBuilderGizmoMath.SnapAngleRadians(angle, step), 5);
    }

    [Theory]
    [InlineData(1.5707964f, 1)]
    [InlineData(-1.5707964f, -1)]
    [InlineData(3.1415927f, 2)]
    [InlineData(-3.1415927f, -2)]
    [InlineData(4.712389f, -1)]
    [InlineData(-4.712389f, 1)]
    [InlineData(6.2831855f, 0)]
    public void QuarterTurnSnapReturnsEquivalentGridRotation(float angleRadians, int expected)
    {
        Assert.Equal(expected, ShipBuilderGizmoMath.SnapQuarterTurns(angleRadians));
    }

    [Fact]
    public void QuarterTurnSnapRejectsNonFiniteAngles()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => ShipBuilderGizmoMath.SnapQuarterTurns(float.NaN));
    }

    [Fact]
    public void SignedAngleUsesTheRequestedAxisDirection()
    {
        Assert.True(ShipBuilderGizmoMath.TryGetSignedAngle(
            Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, out float positive));
        Assert.True(ShipBuilderGizmoMath.TryGetSignedAngle(
            Vector3.UnitX, -Vector3.UnitY, Vector3.UnitZ, out float negative));

        Assert.Equal(MathF.PI / 2f, positive, 5);
        Assert.Equal(-MathF.PI / 2f, negative, 5);
    }

    [Fact]
    public void SignedAngleRejectsDegenerateProjectedDirections()
    {
        Assert.False(ShipBuilderGizmoMath.TryGetSignedAngle(
            Vector3.UnitZ, Vector3.UnitX, Vector3.UnitZ, out float angle));
        Assert.Equal(0f, angle);
    }

    [Fact]
    public void AngleSnapRejectsNonFiniteOrNonPositiveInputs()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => ShipBuilderGizmoMath.SnapAngleRadians(float.NaN, 0.1f));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => ShipBuilderGizmoMath.SnapAngleRadians(0.1f, 0f));
    }
}
