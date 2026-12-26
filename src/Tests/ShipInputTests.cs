using System.Numerics;
using Brutal.GlfwApi;
using GameShared.Components;
using Starforge.Client;
using Xunit;

namespace Starforge.Tests;

public sealed class ShipInputTests
{
    [Fact]
    public void InputState_MapsWAndSToForwardAndReverseMovement()
    {
        var input = new InputState();

        input.OnKey(GlfwKey.W, GlfwKeyAction.Press);
        ShipControlState forward = input.GetShipControlState();
        Assert.Equal(1f, forward.Throttle);

        input.OnKey(GlfwKey.W, GlfwKeyAction.Release);
        input.OnKey(GlfwKey.S, GlfwKeyAction.Press);
        ShipControlState reverse = input.GetShipControlState();
        Assert.Equal(-1f, reverse.Throttle);
    }

    [Fact]
    public void InputState_MapsAAndDToOppositeLateralMovement()
    {
        var input = new InputState();

        input.OnKey(GlfwKey.D, GlfwKeyAction.Press);
        Assert.Equal(1f, input.GetShipControlState().Strafe);

        input.OnKey(GlfwKey.D, GlfwKeyAction.Release);
        input.OnKey(GlfwKey.A, GlfwKeyAction.Press);
        Assert.Equal(-1f, input.GetShipControlState().Strafe);
    }

    [Fact]
    public void InputState_MapsXAndZToOppositeRollDirections()
    {
        var input = new InputState();

        input.OnKey(GlfwKey.X, GlfwKeyAction.Press);
        Assert.Equal(-1f, input.GetShipControlState().Roll);

        input.OnKey(GlfwKey.X, GlfwKeyAction.Release);
        input.OnKey(GlfwKey.Z, GlfwKeyAction.Press);
        Assert.Equal(1f, input.GetShipControlState().Roll);
    }

    [Fact]
    public void InputState_IgnoresObsoleteFlightBindings()
    {
        var input = new InputState();
        input.OnKey(GlfwKey.I, GlfwKeyAction.Press);
        input.OnKey(GlfwKey.K, GlfwKeyAction.Press);
        input.OnKey(GlfwKey.Space, GlfwKeyAction.Press);
        input.OnKey(GlfwKey.LeftControl, GlfwKeyAction.Press);
        input.OnKey(GlfwKey.J, GlfwKeyAction.Press);
        input.OnKey(GlfwKey.L, GlfwKeyAction.Press);
        input.OnKey(GlfwKey.Up, GlfwKeyAction.Press);
        input.OnKey(GlfwKey.Down, GlfwKeyAction.Press);
        input.OnKey(GlfwKey.LeftShift, GlfwKeyAction.Press);

        ShipControlState state = input.GetShipControlState();

        Assert.Equal(0f, state.Throttle);
        Assert.Equal(0f, state.Strafe);
        Assert.Equal(0f, state.Vertical);
        Assert.Equal(0f, state.Pitch);
        Assert.Equal(0f, state.Yaw);
        Assert.Equal(0f, state.Roll);
        Assert.Equal(0f, state.Brake);
    }

    [Fact]
    public void InputState_RightMouseMotionIsConsumedByCameraOrbit()
    {
        var input = new InputState();
        input.OnCursorPos(100, 100);
        input.OnMouseButton(GlfwMouseButton.Right, GlfwButtonAction.Press);

        input.OnCursorPos(120, 100);
        input.OnCursorPos(135, 104);

        Assert.True(input.IsRightMouseDown);
        Assert.Equal((35f, 4f), input.ConsumeOrbitDelta());
        Assert.Equal((0f, 0f), input.ConsumeLookDelta());
    }

    [Fact]
    public void InputState_LookDeltaIsAvailableWithoutRightMouseAndDoesNotSwitchOnRightClick()
    {
        var input = new InputState();
        input.OnCursorPos(100, 100);

        input.OnCursorPos(120, 100);
        Assert.False(input.IsRightMouseDown);
        Assert.Equal((20f, 0f), input.ConsumeLookDelta());

        input.OnMouseButton(GlfwMouseButton.Right, GlfwButtonAction.Press);
        input.OnCursorPos(135, 104);
        Assert.True(input.IsRightMouseDown);
        Assert.Equal((15f, 4f), input.ConsumeLookDelta());

        input.OnMouseButton(GlfwMouseButton.Right, GlfwButtonAction.Release);
        input.OnCursorPos(141, 107);
        Assert.False(input.IsRightMouseDown);
        Assert.Equal((6f, 3f), input.ConsumeLookDelta());
    }
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void CursorModePolicy_UsesNormalCursorForBuilderOrAnyMouseUi(
        bool isBuilderMode,
        bool uiWantsMouse,
        bool expectedNormalCursor)
    {
        Assert.Equal(
            expectedNormalCursor,
            CursorModePolicy.ShouldUseNormalCursor(isBuilderMode, uiWantsMouse));
    }

    [Fact]
    public void InputState_PlayerAimCursorIgnoresSystemCursorWarp()
    {
        var input = new InputState();
        input.OnCursorPos(320d, 240d);
        Assert.Equal((320f, 240f), input.GetAimCursorPosition(1280f, 720f));

        input.ResetCursorDelta(ignoreNextCursorPosition: true);
        input.OnCursorPos(640d, 360d);
        Assert.Equal((320f, 240f), input.GetAimCursorPosition(1280f, 720f));
        Assert.False(input.ConsumeCursorPositionChanged());
        Assert.Equal((0f, 0f), input.ConsumeLookDelta());

        // The first real movement after the synthetic center warp must use the new baseline.
        input.OnCursorPos(650d, 370d);
        Assert.Equal((650f, 370f), input.GetAimCursorPosition(1280f, 720f));
        Assert.True(input.ConsumeCursorPositionChanged());
        Assert.Equal((10f, 10f), input.ConsumeLookDelta());
    }

}

public sealed class ShipAimControllerTests
{
    [Fact]
    public void MouseMovementRightRequestsYawTowardTheRight()
    {
        var controller = new ShipAimController();
        controller.Reset(Quaternion.Identity);

        (float pitch, float yaw) = controller.Update(
            Quaternion.Identity,
            mouseDeltaX: 100f,
            mouseDeltaY: 0f,
            deltaSeconds: 1f / 60f);

        Assert.Equal(0f, pitch);
        Assert.True(yaw < 0f);
        Assert.True(controller.TargetDirection.X > 0f);
    }

    [Fact]
    public void MouseMovementUpRequestsPitchTowardTheSky()
    {
        var controller = new ShipAimController();
        controller.Reset(Quaternion.Identity);

        (float pitch, float yaw) = controller.Update(
            Quaternion.Identity,
            mouseDeltaX: 0f,
            mouseDeltaY: -100f,
            deltaSeconds: 1f / 60f);

        Assert.True(pitch > 0f);
        Assert.Equal(0f, yaw);
        Assert.True(controller.TargetDirection.Y > 0f);
    }

    [Fact]
    public void ResetKeepsTheCurrentShipHeadingWithoutApplyingTorque()
    {
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -0.4f);
        var controller = new ShipAimController();
        controller.Reset(rotation);

        (float pitch, float yaw) = controller.Update(
            rotation,
            mouseDeltaX: 0f,
            mouseDeltaY: 0f,
            deltaSeconds: 1f / 60f);

        Assert.Equal(0f, pitch);
        Assert.Equal(0f, yaw);
    }

    [Fact]
    public void MouseAimClampsPitchBeforeItCanFlipAtThePoles()
    {
        var controller = new ShipAimController();
        controller.Reset(Quaternion.Identity);

        for (int i = 0; i < 10; i++)
            controller.Update(Quaternion.Identity, 0f, -500f, 1f / 60f);

        Assert.InRange(controller.TargetPitch, 0f, 1.48f);
    }

    [Fact]
    public void AimController_FollowsCameraRollAsIndependentShipAxis()
    {
        var controller = new ShipAimController();
        controller.Reset(Quaternion.Identity);
        Quaternion desired = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.5f);

        (float pitch, float yaw, float roll) = controller.UpdateOrientation(
            Quaternion.Identity, desired, 1f / 60f);

        Assert.Equal(0f, pitch, 4);
        Assert.Equal(0f, yaw, 4);
        Assert.True(roll > 0f);
        Assert.InRange(roll, 0f, 1f);
    }

    [Fact]
    public void AimControllerOutputsOnlyFiniteNormalizedCommands()
    {
        var controller = new ShipAimController();
        controller.Reset(Quaternion.Identity);

        (float pitch, float yaw) = controller.Update(
            Quaternion.Identity,
            mouseDeltaX: 500f,
            mouseDeltaY: -500f,
            deltaSeconds: 1f / 60f);

        Assert.True(float.IsFinite(pitch));
        Assert.True(float.IsFinite(yaw));
        Assert.InRange(pitch, -1f, 1f);
        Assert.InRange(yaw, -1f, 1f);
    }
}
