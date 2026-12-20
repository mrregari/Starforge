using Brutal.GlfwApi;
using GameShared.Components;
using Starforge.Client;
using Xunit;

namespace Starforge.Tests;

public sealed class ShipInputTests
{
    [Fact]
    public void InputState_MapsWAndSToForwardAndReverseThrottle()
    {
        var input = new InputState();

        input.OnKey(GlfwKey.W, GlfwKeyAction.Press);
        ShipControlState forward = input.GetShipControlState(ShipSteeringMode.Keyboard, 1f / 60f);
        Assert.Equal(1f, forward.Throttle);

        input.OnKey(GlfwKey.W, GlfwKeyAction.Release);
        input.OnKey(GlfwKey.S, GlfwKeyAction.Press);
        ShipControlState reverse = input.GetShipControlState(ShipSteeringMode.Keyboard, 1f / 60f);
        Assert.Equal(-1f, reverse.Throttle);
    }

    [Fact]
    public void InputState_MapsAAndDToOppositeStrafeDirections()
    {
        var input = new InputState();

        input.OnKey(GlfwKey.D, GlfwKeyAction.Press);
        ShipControlState right = input.GetShipControlState(ShipSteeringMode.Keyboard, 1f / 60f);
        Assert.Equal(1f, right.Strafe);

        input.OnKey(GlfwKey.D, GlfwKeyAction.Release);
        input.OnKey(GlfwKey.A, GlfwKeyAction.Press);
        ShipControlState left = input.GetShipControlState(ShipSteeringMode.Keyboard, 1f / 60f);
        Assert.Equal(-1f, left.Strafe);
    }

    [Fact]
    public void InputState_MapsSpaceAndControlToVerticalThrust()
    {
        var input = new InputState();

        input.OnKey(GlfwKey.Space, GlfwKeyAction.Press);
        ShipControlState lift = input.GetShipControlState(ShipSteeringMode.Keyboard, 1f / 60f);
        Assert.Equal(1f, lift.Vertical);

        input.OnKey(GlfwKey.Space, GlfwKeyAction.Release);
        input.OnKey(GlfwKey.LeftControl, GlfwKeyAction.Press);
        ShipControlState descend = input.GetShipControlState(ShipSteeringMode.Keyboard, 1f / 60f);
        Assert.Equal(-1f, descend.Vertical);
    }

    [Fact]
    public void InputState_CombinesOppositeVerticalKeysWithoutAddingExtraThrust()
    {
        var input = new InputState();
        input.OnKey(GlfwKey.Space, GlfwKeyAction.Press);
        input.OnKey(GlfwKey.LeftControl, GlfwKeyAction.Press);

        ShipControlState state = input.GetShipControlState(ShipSteeringMode.Keyboard, 1f / 60f);

        Assert.Equal(0f, state.Vertical);
        Assert.True(state.IsValid);
    }

    [Fact]
    public void InputState_MapsShiftToActiveBraking()
    {
        var input = new InputState();

        input.OnKey(GlfwKey.LeftShift, GlfwKeyAction.Press);
        ShipControlState braking = input.GetShipControlState(ShipSteeringMode.Keyboard, 1f / 60f);
        Assert.Equal(1f, braking.Brake);

        input.OnKey(GlfwKey.LeftShift, GlfwKeyAction.Release);
        ShipControlState released = input.GetShipControlState(ShipSteeringMode.Keyboard, 1f / 60f);
        Assert.Equal(0f, released.Brake);
        Assert.True(released.IsValid);
    }

    [Fact]
    public void ShipControlState_RejectsInvalidBrakeInput()
    {
        Assert.False(new ShipControlState(0f, 0f, 0f, 0f, Brake: -0.1f).IsValid);
        Assert.False(new ShipControlState(0f, 0f, 0f, 0f, Brake: 1.1f).IsValid);
    }
}
