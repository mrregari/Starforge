using Starforge.Client;
using Xunit;

namespace Starforge.Tests;

public sealed class ShipCursorSteeringTests
{
    private const float Width = 1280f;
    private const float Height = 720f;
    private const float CenterX = Width * 0.5f;
    private const float CenterY = Height * 0.5f;

    [Fact]
    public void CenterPointerProducesNoRotationCommand()
    {
        (float pitch, float yaw) = ShipCursorSteering.FromCursorPosition(
            CenterX, CenterY, Width, Height);

        Assert.Equal(0f, pitch);
        Assert.Equal(0f, yaw);
    }

    [Fact]
    public void CursorRightRequestsRightTurnAndScalesWithDistanceFromCenter()
    {
        (float pitch, float yaw) = ShipCursorSteering.FromCursorPosition(
            Width * 0.75f, CenterY, Width, Height);

        Assert.Equal(0f, pitch);
        Assert.True(yaw < 0f);
        Assert.InRange(-yaw, 0.47f, 0.49f);
    }

    [Fact]
    public void CursorAtHorizontalEdgesRequestsMaximumOppositeTurnRates()
    {
        (_, float rightEdgeYaw) = ShipCursorSteering.FromCursorPosition(
            Width, CenterY, Width, Height);
        (_, float leftEdgeYaw) = ShipCursorSteering.FromCursorPosition(
            0f, CenterY, Width, Height);

        Assert.Equal(-1f, rightEdgeYaw);
        Assert.Equal(1f, leftEdgeYaw);
    }

    [Fact]
    public void CursorAboveAndBelowCenterRequestsPitchInOppositeDirections()
    {
        (float topPitch, _) = ShipCursorSteering.FromCursorPosition(
            CenterX, 0f, Width, Height);
        (float bottomPitch, _) = ShipCursorSteering.FromCursorPosition(
            CenterX, Height, Width, Height);

        Assert.Equal(1f, topPitch);
        Assert.Equal(-1f, bottomPitch);
    }

    [Fact]
    public void SmallCursorOffsetInsideDeadZoneDoesNotRotateTheShip()
    {
        (float pitch, float yaw) = ShipCursorSteering.FromCursorPosition(
            CenterX + 10f, CenterY - 5f, Width, Height);

        Assert.Equal(0f, pitch);
        Assert.Equal(0f, yaw);
    }

    [Fact]
    public void CursorOutsideWindowIsSafelyClampedToMaximumCommand()
    {
        (float pitch, float yaw) = ShipCursorSteering.FromCursorPosition(
            Width * 2f, CenterY, Width, Height);

        Assert.Equal(0f, pitch);
        Assert.Equal(-1f, yaw);
    }

    [Fact]
    public void InvalidViewportOrCoordinatesReturnNeutralInput()
    {
        Assert.Equal((0f, 0f), ShipCursorSteering.FromCursorPosition(
            float.NaN, CenterY, Width, Height));
        Assert.Equal((0f, 0f), ShipCursorSteering.FromCursorPosition(
            CenterX, CenterY, 0f, Height));
    }
}
