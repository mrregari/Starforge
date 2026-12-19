using Brutal.GlfwApi;
using GameShared.Components;
using Starforge.Client;
using Xunit;

namespace Starforge.Tests;

public sealed class ShipInputTests
{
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
}
