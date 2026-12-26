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
    public void TryProjectDirectionToScreen_TracksWorldAimAsCameraFollowsIt()
    {
        const float width = 1280f;
        const float height = 720f;
        var camera = new FreeCamera { FollowResponsiveness = 8f };
        camera.BeginOrbit(Vector3.Zero, 27f);

        Assert.True(camera.TryCreateScreenRay(
            900f, 360f, width, height, out _, out Vector3 aimDirection));
        Assert.True(camera.TryProjectDirectionToScreen(
            aimDirection, width, height, out Vector2 initialPosition));
        Assert.InRange(initialPosition.X, 899.9f, 900.1f);
        Assert.InRange(initialPosition.Y, 359.9f, 360.1f);

        float targetYaw = MathF.Atan2(aimDirection.X, -aimDirection.Z);
        float targetPitch = MathF.Asin(Math.Clamp(aimDirection.Y, -1f, 1f));
        camera.FollowOrientation(targetYaw, targetPitch, 0.1f);

        Assert.True(camera.TryProjectDirectionToScreen(
            aimDirection, width, height, out Vector2 followedPosition));
        Assert.True(followedPosition.X < initialPosition.X);
        Assert.True(followedPosition.X > width * 0.5f);
        Assert.InRange(followedPosition.Y, 359.9f, 360.1f);

        camera.FollowOrientation(targetYaw, targetPitch, 1f);
        Assert.True(camera.TryProjectDirectionToScreen(
            aimDirection, width, height, out Vector2 centeredPosition));
        Assert.InRange(centeredPosition.X, width * 0.5f - 0.1f, width * 0.5f + 0.1f);
        Assert.InRange(centeredPosition.Y, height * 0.5f - 0.1f, height * 0.5f + 0.1f);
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
    [Fact]
    public void Rotate_ChangesFlightViewDirectionImmediatelyWithoutFollowSmoothing()
    {
        var camera = new FreeCamera { MouseSensitivity = 0.0025f };
        camera.BeginOrbit(Vector3.Zero, 27f);
        Vector3 initialForward = camera.Forward;

        camera.Rotate(100f, -40f);

        Assert.Equal(0.25f, camera.Yaw, 5);
        Assert.Equal(0.1f, camera.Pitch, 5);
        Assert.True(Vector3.Distance(initialForward, camera.Forward) > 0.1f);
        Assert.Equal(
            Vector3.Normalize(new Vector3(
                MathF.Sin(0.25f) * MathF.Cos(0.1f),
                MathF.Sin(0.1f),
                -MathF.Cos(0.25f) * MathF.Cos(0.1f))),
            camera.Forward);
    }

    [Fact]
    public void ExplicitFlightOrientation_CanLookPastVerticalWithoutPitchClamp()
    {
        var camera = new FreeCamera { MouseSensitivity = 0.0025f };
        camera.BeginOrbit(Vector3.Zero, 27f);
        camera.SetOrientation(Quaternion.Identity);

        camera.Rotate(0f, -800f);

        Assert.True(camera.Forward.Y > 0.8f,
            $"Camera should pass the old world-pitch pole: forward={camera.Forward}.");
        Assert.True(float.IsFinite(camera.Forward.X));
        Assert.True(float.IsFinite(camera.Forward.Y));
        Assert.True(float.IsFinite(camera.Forward.Z));
        Assert.True(float.IsFinite(camera.Up.X));
        Assert.True(float.IsFinite(camera.Up.Y));
        Assert.True(float.IsFinite(camera.Up.Z));
    }

    [Fact]
    public void ExplicitFlightOrientation_CompletesAFull360DegreePitchRotation()
    {
        var camera = new FreeCamera { MouseSensitivity = 0.0025f };
        camera.BeginOrbit(Vector3.Zero, 27f);
        camera.SetOrientation(Quaternion.Identity);

        for (int step = 0; step < 4; step++)
            camera.Rotate(0f, -628f);

        Assert.True(Vector3.Distance(camera.Forward, -Vector3.UnitZ) < 0.01f,
            $"A complete orbit should return the view to its starting direction: {camera.Forward}.");
        Assert.True(Vector3.Distance(camera.Up, Vector3.UnitY) < 0.01f,
            $"A complete orbit should restore the camera horizon: {camera.Up}.");
    }

    [Fact]
    public void ExplicitFlightOrientation_MouseRightTurnsViewRight()
    {
        var camera = new FreeCamera { MouseSensitivity = 0.0025f };
        camera.BeginOrbit(Vector3.Zero, 27f);
        camera.SetOrientation(Quaternion.Identity);

        camera.Rotate(100f, 0f);

        Assert.True(camera.Forward.X > 0f,
            $"Mouse-right should turn the view toward positive X: {camera.Forward}.");
    }

    [Fact]
    public void RollAroundForward_ChangesCameraHorizonWithoutChangingAim()
    {
        var camera = new FreeCamera();
        camera.BeginOrbit(Vector3.Zero, 27f);
        camera.SetOrientation(Quaternion.Identity);
        Vector3 initialForward = camera.Forward;
        Vector3 initialUp = camera.Up;

        camera.RollAroundForward(MathF.PI / 2f);

        Assert.True(Vector3.Distance(initialForward, camera.Forward) < 1e-5f);
        Assert.True(Vector3.Dot(initialUp, camera.Up) < 0.1f,
            $"Rolling should rotate the camera's own horizon: up={camera.Up}.");
    }
}
