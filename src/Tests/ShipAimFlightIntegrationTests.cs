using Engine.Camera;
using Starforge.Client;
using System.Numerics;
using Engine.Entities;
using GameShared.Components;
using GameShared.Content;
using Xunit;

namespace Starforge.Tests;

public sealed class ShipAimFlightIntegrationTests
{
    [Fact]
    public void StarterShip_FollowsMouseAimThroughItsRealActuators()
    {
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        Entity ship = entities.Spawn("ship_scout");
        ship.SetComponent(new ShipStructureComponent(StarterShipFactory.Create(content.Blocks)));

        TransformComponent transform = ship.GetComponent<TransformComponent>();
        transform.Position = new Vector3(0f, 100f, 0f);

        ShipControlComponent controls = ship.GetComponent<ShipControlComponent>();
        PhysicsComponent physics = ship.GetComponent<PhysicsComponent>();
        var aimController = new ShipAimController();
        aimController.Reset(transform.Rotation);
        var camera = new FreeCamera { MouseSensitivity = 0.0025f };
        camera.BeginOrbit(transform.Position + Vector3.UnitY * 2.5f, 27f);
        var systems = content.CreateSystemRunner();

        // Mouse movement rotates the camera immediately. Its forward vector becomes the
        // persistent aim target; the ship must then turn toward it through real actuators.
        camera.Rotate(100f, -40f);
        Vector3 cameraDirection = camera.Forward;
        aimController.SetTargetDirection(cameraDirection);
        Vector3 initialShipForward = Vector3.Normalize(
            Vector3.Transform(-Vector3.UnitZ, transform.Rotation));
        Assert.True(Vector3.Dot(initialShipForward, cameraDirection) < 0.99f);

        const float deltaSeconds = 1f / 60f;
        const int simulationTicks = 600;
        for (int tick = 0; tick < simulationTicks; tick++)
        {
            (float pitch, float yaw) = aimController.Update(
                transform.Rotation,
                mouseDeltaX: 0f,
                mouseDeltaY: 0f,
                deltaSeconds);

            controls.SetInput(new ShipControlState(
                Throttle: 0f,
                Pitch: pitch,
                Yaw: yaw,
                Roll: 0f));

            systems.Update(entities, deltaSeconds);
        }

        Assert.True(Vector3.Distance(cameraDirection, camera.Forward) < 1e-6f,
            "The camera must stay fixed on the mouse-selected direction while the ship catches up.");

        Vector3 actualForward = Vector3.Normalize(
            Vector3.Transform(-Vector3.UnitZ, transform.Rotation));
        float alignment = Vector3.Dot(actualForward, aimController.TargetDirection);

        Assert.True(
            alignment > 0.98f,
            $"Starter ship did not reach mouse aim: alignment={alignment:F3}, " +
            $"forward={actualForward}, target={aimController.TargetDirection}, " +
            $"angularVelocity={physics.AngularVelocity}.");
        Assert.True(
            physics.AngularVelocity.Length() < 0.2f,
            $"Starter ship kept rotating after reaching aim: angularVelocity={physics.AngularVelocity}.");
    }
}
