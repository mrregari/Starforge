using System.Numerics;
using Engine.Camera;
using Xunit;

namespace Starforge.Tests;

public sealed class FollowCameraTests
{
    [Fact]
    public void FollowTarget_SmoothlyTracksShipPosition()
    {
        var camera = new FreeCamera { TargetFollowResponsiveness = 10f };
        camera.BeginOrbit(Vector3.Zero, 27f);

        camera.FollowTarget(new Vector3(10f, 0f, 0f), 0.1f);

        Assert.InRange(camera.OrbitTarget.X, 0f, 10f);
        Assert.True(camera.OrbitTarget.X > 0f);
        Assert.True(camera.OrbitTarget.X < 10f);
    }

    [Fact]
    public void FollowOrientation_ReturnsBehindShipAfterFreeLook()
    {
        var camera = new FreeCamera { FollowResponsiveness = 7f };
        camera.BeginOrbit(Vector3.Zero, 27f);
        camera.Rotate(400f, 0f);
        float freeLookYaw = camera.Yaw;

        camera.FollowOrientation(0f, -0.18f, 0.1f);

        Assert.True(MathF.Abs(camera.Yaw) < MathF.Abs(freeLookYaw));
        Assert.True(camera.Yaw > 0f);
    }

    [Fact]
    public void FollowOrientation_PlacesCameraAboveAndBehindShip()
    {
        var camera = new FreeCamera();
        camera.BeginOrbit(Vector3.Zero, 27f);

        camera.FollowOrientation(0f, -0.18f, 1f);

        Assert.True(camera.Position.Z > 0f, $"Camera should be behind the ship: {camera.Position}.");
        Assert.True(camera.Position.Y > 0f, $"Camera should be above the ship: {camera.Position}.");
        Assert.True(camera.Position.Z > 20f);
    }
}
