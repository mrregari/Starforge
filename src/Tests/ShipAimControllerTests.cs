using System.Numerics;
using Starforge.Client;
using Xunit;

namespace Starforge.Tests;

public sealed class ShipAimControllerBehaviorTests
{
    [Fact]
    public void MouseMovementChangesCameraAimTarget()
    {
        var controller = new ShipAimController();
        controller.Reset(Quaternion.Identity);

        controller.Update(Quaternion.Identity, 100f, 0f, 1f / 60f);

        Assert.True(controller.TargetYaw > 0f);
        Assert.True(controller.TargetDirection.X > 0f);
    }

    [Fact]
    public void AbsoluteWorldDirectionSetsAimTarget()
    {
        var controller = new ShipAimController();
        controller.Reset(Quaternion.Identity);
        Vector3 expected = Vector3.Normalize(new Vector3(0.4f, 0.3f, -0.8f));

        controller.SetTargetDirection(expected);

        Assert.True(Vector3.Distance(expected, controller.TargetDirection) < 1e-5f);
    }

    [Fact]
    public void NoMouseMovementKeepsAimTargetStable()
    {
        var controller = new ShipAimController();
        controller.Reset(Quaternion.Identity);
        float initialYaw = controller.TargetYaw;
        float initialPitch = controller.TargetPitch;

        controller.Update(Quaternion.Identity, 0f, 0f, 1f / 60f);

        Assert.Equal(initialYaw, controller.TargetYaw);
        Assert.Equal(initialPitch, controller.TargetPitch);
    }

    [Fact]
    public void MouseVerticalMovementChangesPitch()
    {
        var controller = new ShipAimController();
        controller.Reset(Quaternion.Identity);

        controller.Update(Quaternion.Identity, 0f, -100f, 1f / 60f);

        Assert.True(controller.TargetPitch > 0f);
        Assert.True(controller.TargetDirection.Y > 0f);
    }

    [Fact]
    public void TargetDirectionIsIndependentFromCurrentShipRotation()
    {
        var controller = new ShipAimController();
        controller.Reset(Quaternion.Identity);
        controller.Update(Quaternion.Identity, 120f, 0f, 1f / 60f);
        float targetYaw = controller.TargetYaw;

        Quaternion turnedShip = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1f);
        controller.Update(turnedShip, 0f, 0f, 1f / 60f);

        Assert.Equal(targetYaw, controller.TargetYaw);
    }
}
