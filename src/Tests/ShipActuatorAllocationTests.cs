using System.Numerics;
using Engine.Entities;
using Engine.Prototypes;
using Engine.Structures;
using Engine.World;
using GameShared.Components;
using GameShared.Content;
using GameShared.Systems;
using Xunit;

namespace Starforge.Tests;

public sealed class ShipActuatorAllocationTests
{
    private const string CorePrototype = """
        id: block_core
        name: Ядро
        components:
          - type: shipBlock
            properties:
              mass: "1"
              maxHealth: "100"
              isCore: "true"
              buildable: "false"
        """;

    private const string BaseShipPrototype = """
        id: base_ship
        abstract: true
        components:
          - type: transform
          - type: physics
            properties:
              mass: "100"
          - type: shipControl
        """;

    private const string ScoutPrototype = """
        id: ship_scout
        parent: base_ship
        name: Тестовый корабль
        """;

    private const string ReactorPrototype = """
        id: block_reactor
        name: Реактор
        components:
          - type: shipBlock
            properties:
              mass: "1"
              maxHealth: "100"
              powerOutput: "100"
        """;

    [Fact]
    public void AttitudeThruster_ProducesRequestedTorqueAndPreservesLinearSideEffect()
    {
        const string attitude = """
            id: block_attitude
            name: Сопло ориентации
            components:
              - type: shipBlock
                properties:
                  mass: "1"
                  maxHealth: "20"
              - type: shipActuator
                properties:
                  role: "AttitudeThruster"
                  maxThrust: "20"
                  thrustDirection: "0,0,-1"
                  powerDraw: "2"
                  responseTimeSeconds: "0"
                  priority: "1"
            """;
        Fixture fixture = CreateFixture(100f, [attitude], ("block_attitude", 1, 0, 0));

        ShipThrustWrench wrench = fixture.Component.SimulateActuators(
            new ShipControlState(0f, 0f, 1f, 0f),
            Vector3.Zero,
            0.1f,
            3f);

        Assert.Equal(0f, wrench.Force.X, 5);
        Assert.Equal(0f, wrench.Force.Y, 5);
        Assert.Equal(-20f, wrench.Force.Z, 4);
        Assert.Equal(0f, wrench.Torque.X, 5);
        Assert.Equal(20f, wrench.Torque.Y, 4);
        Assert.Equal(0f, wrench.Torque.Z, 5);
    }

    [Fact]
    public void VectoringEngine_StaysInsideConfiguredGimbalCone()
    {
        const string vectoring = """
            id: block_vectoring
            name: Векторный двигатель
            components:
              - type: shipBlock
                properties:
                  mass: "1"
                  maxHealth: "20"
              - type: shipActuator
                properties:
                  role: "VectoringEngine"
                  maxThrust: "50"
                  thrustDirection: "0,0,-1"
                  maxGimbalAngleDegrees: "20"
                  responseTimeSeconds: "0"
                  powerDraw: "1"
            """;
        Fixture fixture = CreateFixture(100f, [vectoring], ("block_vectoring", 1, 0, 0));

        ShipThrustWrench wrench = fixture.Component.SimulateActuators(
            new ShipControlState(0f, 0f, 0f, 0f, Strafe: 1f),
            Vector3.Zero,
            0.1f,
            3f);

        Assert.True(wrench.Force.X > 0f);
        Assert.True(wrench.Force.Z < 0f);
        float angle = MathF.Acos(Math.Clamp(
            Vector3.Dot(Vector3.Normalize(wrench.Force), -Vector3.UnitZ),
            -1f,
            1f)) * (180f / MathF.PI);
        Assert.InRange(angle, 19.9f, 20.1f);
    }

    [Fact]
    public void BrakeThruster_UsesRealForceOppositeVelocityAndDoesNotOvershoot()
    {
        const string brake = """
            id: block_brake
            name: Тормозное сопло
            components:
              - type: shipBlock
                properties:
                  mass: "1"
                  maxHealth: "20"
              - type: shipActuator
                properties:
                  role: "BrakeThruster"
                  maxThrust: "60"
                  thrustDirection: "0,0,-1"
                  responseTimeSeconds: "0"
                  powerDraw: "2"
                  heatOutput: "1"
            """;
        Fixture fixture = CreateFixture(100f, [brake], ("block_brake", 1, 0, 0));

        ShipThrustWrench wrench = fixture.Component.SimulateActuators(
            new ShipControlState(0f, 0f, 0f, 0f, Brake: 1f),
            Vector3.UnitZ,
            0.1f,
            3f);

        Assert.Equal(-30f, wrench.Force.Z, 3);
        Assert.Equal(0f, wrench.Force.X, 5);
        Assert.Equal(0f, wrench.Force.Y, 5);

        Fixture stationary = CreateFixture(100f, [brake], ("block_brake", 1, 0, 0));
        ShipThrustWrench noForce = stationary.Component.SimulateActuators(
            new ShipControlState(0f, 0f, 0f, 0f, Brake: 1f),
            Vector3.Zero,
            0.1f,
            3f);
        Assert.Equal(Vector3.Zero, noForce.Force);
    }

    [Fact]
    public void NeutralTranslationInput_UsesAvailableManeuveringThrustersToStopTheShip()
    {
        const string reverseThruster = """
            id: block_reverse_thruster
            name: Обратное сопло
            components:
              - type: shipBlock
                properties:
                  mass: "1"
                  maxHealth: "20"
              - type: shipActuator
                properties:
                  role: "ManeuveringThruster"
                  maxThrust: "60"
                  thrustDirection: "0,0,-1"
                  responseTimeSeconds: "0"
                  powerDraw: "2"
            """;
        Fixture fixture = CreateFixture(100f, [reverseThruster], ("block_reverse_thruster", 1, 0, 0));

        ShipThrustWrench wrench = fixture.Component.SimulateActuators(
            ShipControlState.Neutral,
            Vector3.UnitZ,
            0.1f,
            3f);

        Assert.Equal(-30f, wrench.Force.Z, 3);
        Assert.Equal(0f, wrench.Force.X, 5);
        Assert.Equal(0f, wrench.Force.Y, 5);
    }

    [Fact]
    public void ReactionWheel_SaturatesThenCanUnloadByReversingCommand()
    {
        const string wheel = """
            id: block_wheel
            name: Маховик
            components:
              - type: shipBlock
                properties:
                  mass: "1"
                  maxHealth: "20"
              - type: shipActuator
                properties:
                  role: "ReactionWheel"
                  maxTorque: "10"
                  torqueDirection: "0,1,0"
                  maxAngularMomentum: "1"
                  powerDraw: "1"
                  responseTimeSeconds: "0"
            """;
        Fixture fixture = CreateFixture(100f, [wheel], ("block_wheel", 1, 0, 0));

        ShipThrustWrench first = fixture.Component.SimulateActuators(
            new ShipControlState(0f, 0f, 1f, 0f),
            Vector3.Zero,
            0.1f,
            3f);
        ShipThrustWrench saturated = fixture.Component.SimulateActuators(
            new ShipControlState(0f, 0f, 1f, 0f),
            Vector3.Zero,
            0.1f,
            3f);
        ShipThrustWrench reversed = fixture.Component.SimulateActuators(
            new ShipControlState(0f, 0f, -1f, 0f),
            Vector3.Zero,
            0.1f,
            3f);

        Assert.Equal(10f, first.Torque.Y, 4);
        Assert.Equal(0f, saturated.Torque.Y, 4);
        Assert.Equal(-10f, reversed.Torque.Y, 4);
        Assert.Equal(Vector3.Zero, first.Force);
    }

    [Fact]
    public void Allocator_RespectsPriorityWhenReactorPowerIsInsufficient()
    {
        const string pitchWheel = """
            id: block_pitch_wheel
            name: Маховик тангажа
            components:
              - type: shipBlock
                properties:
                  mass: "1"
                  maxHealth: "20"
              - type: shipActuator
                properties:
                  role: "ReactionWheel"
                  maxTorque: "10"
                  torqueDirection: "1,0,0"
                  maxAngularMomentum: "100"
                  powerDraw: "5"
                  responseTimeSeconds: "0"
                  priority: "1"
            """;
        const string yawWheel = """
            id: block_yaw_wheel
            name: Маховик рыскания
            components:
              - type: shipBlock
                properties:
                  mass: "1"
                  maxHealth: "20"
              - type: shipActuator
                properties:
                  role: "ReactionWheel"
                  maxTorque: "10"
                  torqueDirection: "0,1,0"
                  maxAngularMomentum: "100"
                  powerDraw: "5"
                  responseTimeSeconds: "0"
                  priority: "10"
            """;
        Fixture fixture = CreateFixture(
            5f,
            [pitchWheel, yawWheel],
            ("block_pitch_wheel", 1, 0, 0),
            ("block_yaw_wheel", 0, 1, 0));

        ShipThrustWrench wrench = fixture.Component.SimulateActuators(
            new ShipControlState(0f, Pitch: 1f, Yaw: 1f, Roll: 0f),
            Vector3.Zero,
            0.1f,
            4f);

        Assert.Equal(10f, wrench.Torque.X, 4);
        Assert.Equal(0f, wrench.Torque.Y, 4);
        Assert.Equal(5f, fixture.Component.LastActuatorPowerDraw, 4);
    }

    [Fact]
    public void ShipControlSystem_UsesBrakeThrusterForAuthoritativeVelocityChange()
    {
        const string brake = """
            id: block_brake
            name: Тормозное сопло
            components:
              - type: shipBlock
                properties:
                  mass: "1"
                  maxHealth: "20"
              - type: shipActuator
                properties:
                  role: "BrakeThruster"
                  maxThrust: "60"
                  thrustDirection: "0,0,-1"
                  responseTimeSeconds: "0"
                  powerDraw: "2"
                  heatOutput: "1"
            """;
        Fixture fixture = CreateFixture(100f, [brake], ("block_brake", 1, 0, 0));
        var entities = new EntityManager(new EntityFactory(fixture.Prototypes, fixture.Factories));
        Entity ship = entities.Spawn("ship_scout");
        ship.SetComponent(fixture.Component);
        PhysicsComponent physics = ship.GetComponent<PhysicsComponent>();
        physics.LinearVelocity = Vector3.UnitZ;
        ship.GetComponent<ShipControlComponent>().SetInput(
            new ShipControlState(0f, 0f, 0f, 0f, Brake: 1f));

        new ShipControlSystem().Update(entities, 0.1f);

        Assert.Equal(Vector3.Zero, physics.LinearVelocity);
        Assert.True(fixture.Component.LastActuatorPowerDraw > 0f);
        Assert.True(fixture.Component.LastActuatorHeatGenerated > 0f);
    }

    [Fact]
    public void ShipControlSystem_RotatesWithoutAttitudeEnginesAndLargeShipsTurnSlower()
    {
        Fixture smallFixture = CreateFixture(100f, []);
        Fixture largeFixture = CreateFixture(
            100f,
            [],
            ("block_reactor", -3, 0, 0),
            ("block_reactor", -2, 0, 0),
            ("block_reactor", 1, 0, 0),
            ("block_reactor", 2, 0, 0),
            ("block_reactor", 3, 0, 0));

        static (EntityManager Entities, PhysicsComponent Physics) CreateControlledShip(Fixture fixture)
        {
            var entities = new EntityManager(new EntityFactory(fixture.Prototypes, fixture.Factories));
            Entity ship = entities.Spawn("ship_scout");
            ship.SetComponent(fixture.Component);
            ship.GetComponent<ShipControlComponent>().SetInput(
                new ShipControlState(0f, Pitch: 0f, Yaw: 1f, Roll: 0f));
            return (entities, ship.GetComponent<PhysicsComponent>());
        }

        var small = CreateControlledShip(smallFixture);
        var large = CreateControlledShip(largeFixture);
        var controlSystem = new ShipControlSystem();

        controlSystem.Update(small.Entities, 0.1f);
        controlSystem.Update(large.Entities, 0.1f);

        float smallTurnRate = small.Physics.AngularVelocity.Length();
        float largeTurnRate = large.Physics.AngularVelocity.Length();

        Assert.True(smallTurnRate > 0f);
        Assert.True(largeTurnRate > 0f);
        Assert.True(smallTurnRate > largeTurnRate);
    }

    [Fact]
    public void ActuatorResponseTime_SmoothsOutputWithoutChangingItsDirection()
    {
        const string vectoring = """
            id: block_vectoring
            name: Медленный векторный двигатель
            components:
              - type: shipBlock
                properties:
                  mass: "1"
                  maxHealth: "20"
              - type: shipActuator
                properties:
                  role: "VectoringEngine"
                  maxThrust: "20"
                  thrustDirection: "0,0,-1"
                  maxGimbalAngleDegrees: "90"
                  responseTimeSeconds: "0.5"
                  powerDraw: "1"
            """;
        Fixture fixture = CreateFixture(100f, [vectoring], ("block_vectoring", 1, 0, 0));

        ShipThrustWrench wrench = fixture.Component.SimulateActuators(
            new ShipControlState(0f, 0f, 0f, 0f, Strafe: 1f),
            Vector3.Zero,
            0.1f,
            3f);

        Assert.True(wrench.Force.X > 0f);
        Assert.True(wrench.Force.Z < 0f);
        Assert.True(wrench.Force.Length() < 20f);
    }


    [Fact]
    public void ActuatorAllocator_ReusesCommandWorkspaceWithoutPerTickAllocations()
    {
        const string thruster = """
            id: block_workspace_thruster
            name: Тестовый двигатель
            components:
              - type: shipBlock
                properties:
                  mass: "1"
                  maxHealth: "20"
              - type: shipActuator
                properties:
                  role: "ManeuveringThruster"
                  maxThrust: "20"
                  thrustDirection: "0,0,-1"
                  responseTimeSeconds: "0"
                  powerDraw: "1"
            """;

        Fixture fixture = CreateFixture(
            100f,
            [thruster],
            ("block_workspace_thruster", 1, 0, 0),
            ("block_workspace_thruster", 0, 1, 0),
            ("block_workspace_thruster", 0, -1, 0),
            ("block_workspace_thruster", 0, 0, 1),
            ("block_workspace_thruster", 0, 0, -1),
            ("block_workspace_thruster", 2, 0, 0));
        ShipControlState input = new(1f, 0f, 0f, 0f);

        // Прогреваем кеш геометрии, runtime-состояния и буфер команд до замера.
        for (int tick = 0; tick < 32; tick++)
            fixture.Component.SimulateActuators(input, Vector3.Zero, 1f / 60f, 100f);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int tick = 0; tick < 256; tick++)
            fixture.Component.SimulateActuators(input, Vector3.Zero, 1f / 60f, 100f);
        long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        Assert.InRange(
            allocatedBytes,
            0,
            64);
    }

    private static Fixture CreateFixture(
        float reactorPower,
        string[] actuatorPrototypes,
        params (string Prototype, int X, int Y, int Z)[] placements)
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml(CorePrototype);
        foreach (string actuatorPrototype in actuatorPrototypes)
            prototypes.LoadYaml(actuatorPrototype);
        string reactor = ReactorPrototype.Replace(
            "powerOutput: \"100\"",
            $"powerOutput: \"{reactorPower.ToString(System.Globalization.CultureInfo.InvariantCulture)}\"");
        prototypes.LoadYaml(reactor);
        prototypes.LoadYaml(BaseShipPrototype);
        prototypes.LoadYaml(ScoutPrototype);

        var factories = GameComponentFactories.CreateDefault();
        factories.ValidateAll(prototypes);
        var registry = BlockRegistry.Build(prototypes, factories);
        var structure = new BlockStructure("actuator-allocation-test", 7, 7, 7, registry);

        foreach ((string prototype, int x, int y, int z) in placements)
        {
            Assert.True(structure.PlaceBlockAt(
                structure.Core.X + x,
                structure.Core.Y + y,
                structure.Core.Z + z,
                prototype));
        }

        Assert.True(structure.PlaceBlockAt(
            structure.Core.X - 1,
            structure.Core.Y,
            structure.Core.Z,
            "block_reactor"));

        return new Fixture(
            prototypes,
            factories,
            structure,
            new ShipStructureComponent(structure));
    }

    private sealed record Fixture(
        PrototypeManager Prototypes,
        ComponentFactoryRegistry Factories,
        BlockStructure Structure,
        ShipStructureComponent Component);
}
