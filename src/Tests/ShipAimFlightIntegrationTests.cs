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
        var systems = content.CreateSystemRunner();

        const float deltaSeconds = 1f / 60f;
        const int simulationTicks = 600;
        for (int tick = 0; tick < simulationTicks; tick++)
        {
            // Один mouse-look импульс задаёт новый курс; после него игрок ничего
            // не нажимает, а контроллер должен самостоятельно довести корабль до цели.
            float mouseDeltaX = tick == 0 ? 100f : 0f;
            float mouseDeltaY = tick == 0 ? -40f : 0f;
            (float pitch, float yaw) = aimController.Update(
                transform.Rotation,
                mouseDeltaX,
                mouseDeltaY,
                deltaSeconds);

            controls.SetInput(new ShipControlState(
                Throttle: 0f,
                Pitch: pitch,
                Yaw: yaw,
                Roll: 0f));

            systems.Update(entities, deltaSeconds);
        }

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
