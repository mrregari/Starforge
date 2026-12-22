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

public sealed class ShipPropulsionTests
{
    private const string CorePrototype = """
        id: block_core
        name: Ядро
        components:
          - type: shipBlock
            properties:
              mass: "1"
              maxHealth: "50"
              isCore: "true"
              buildable: "false"
        """;

    private const string EnginePrototype = """
        id: block_engine
        name: Двигатель
        components:
          - type: shipBlock
            properties:
              mass: "2"
              maxHealth: "20"
              maxThrust: "120"
              maneuveringTorque: "30"
              powerDraw: "20"
              thrustDirection: "0,0,-1"
        """;

    private const string SideEnginePrototype = """
        id: block_side_engine
        name: Боковой двигатель
        components:
          - type: shipBlock
            properties:
              mass: "2"
              maxHealth: "20"
              maxThrust: "120"
              powerDraw: "20"
              thrustDirection: "1,0,0"
        """;

    private const string ReactorPrototype = """
        id: block_reactor
        name: Реактор
        components:
          - type: shipBlock
            properties:
              mass: "3"
              maxHealth: "60"
              powerOutput: "60"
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

    [Fact]
    public void ShipBlockComponent_NormalizesAndValidatesPrototypeThrustDirection()
    {
        var normalized = new ShipBlockComponent(
            mass: 1f,
            maxHealth: 20,
            maxThrust: 10f,
            thrustDirection: new Vector3(3f, 0f, 0f));
        Assert.Equal(Vector3.UnitX, normalized.ThrustDirection);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ShipBlockComponent(
                mass: 1f,
                maxHealth: 20,
                maxThrust: 10f,
                thrustDirection: Vector3.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ShipBlockComponent(
                mass: 1f,
                maxHealth: 20,
                maxThrust: 10f,
                thrustDirection: new Vector3(float.MaxValue)));
    }

    [Fact]
    public void ShipActuatorComponent_ValidatesAndNormalizesRoleSpecificCapabilities()
    {
        var vectoring = new ShipActuatorComponent(
            ShipActuatorRole.VectoringEngine,
            maxThrust: 80f,
            thrustDirection: new Vector3(3f, 0f, 0f),
            maxGimbalAngleDegrees: 15f,
            powerDraw: 12f,
            heatOutput: 4f,
            responseTimeSeconds: 0.1f,
            priority: 5);
        Assert.Equal(Vector3.UnitX, vectoring.ThrustDirection);
        Assert.Equal(15f, vectoring.MaxGimbalAngleDegrees);
        Assert.Equal(5, vectoring.Priority);
        Assert.False(vectoring.SupportsDirectTranslation);

        var wheel = new ShipActuatorComponent(
            ShipActuatorRole.ReactionWheel,
            maxTorque: 24f,
            torqueDirection: new Vector3(0f, 0f, 4f),
            maxAngularMomentum: 120f,
            powerDraw: 6f);
        Assert.Equal(Vector3.UnitZ, wheel.TorqueDirection);
        Assert.Equal(24f, wheel.MaxTorque);
        Assert.Equal(120f, wheel.MaxAngularMomentum);

        Assert.Throws<ArgumentException>(() => new ShipActuatorComponent(
            ShipActuatorRole.ReactionWheel,
            maxThrust: 1f,
            maxTorque: 1f,
            maxAngularMomentum: 1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShipActuatorComponent(
            ShipActuatorRole.BrakeThruster,
            maxThrust: 0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShipActuatorComponent(
            ShipActuatorRole.VectoringEngine,
            maxThrust: 20f,
            maxGimbalAngleDegrees: 95f));
        Assert.Throws<ArgumentException>(() => new ShipActuatorComponent(
            ShipActuatorRole.MainEngine,
            maxThrust: 20f,
            maxTorque: 3f));
    }

    [Fact]
    public void BlockRegistry_AdaptsLegacyEnginePropertiesToMainEngineActuator()
    {
        Fixture fixture = CreateFixture(engineCount: 1, includeReactor: true);
        BlockDefinition engine = fixture.Structure.Registry.Get("block_engine");

        Assert.NotNull(engine.Actuator);
        Assert.Equal(ShipActuatorRole.MainEngine, engine.Actuator!.Role);
        Assert.Equal(120f, engine.Actuator.MaxThrust);
        Assert.Equal(20f, engine.Actuator.PowerDraw);
        Assert.Equal(-Vector3.UnitZ, engine.Actuator.ThrustDirection);
    }

    [Fact]
    public void PropulsionStats_AggregateModulesAndScaleWithReactorIntegrity()
    {
        Fixture fixture = CreateFixture(engineCount: 2, includeReactor: true);
        var component = new ShipStructureComponent(fixture.Structure);

        ShipPropulsionStats initial = component.GetPropulsionStats();
        Assert.Equal(240f, initial.MaximumThrust, 3);
        Assert.Equal(60f, initial.MaximumManeuveringTorque, 3);
        Assert.Equal(60f, initial.PowerOutput, 3);
        Assert.Equal(40f, initial.PowerDemand, 3);
        Assert.Equal(1f, initial.PowerAvailability, 3);
        Assert.Equal(240f, initial.AvailableThrust, 3);

        Block reactor = fixture.Structure.Grid.GetBlock(
            fixture.ReactorPosition.X, fixture.ReactorPosition.Y, fixture.ReactorPosition.Z);
        Assert.True(fixture.Structure.Grid.SetBlock(
            fixture.ReactorPosition.X, fixture.ReactorPosition.Y, fixture.ReactorPosition.Z,
            reactor.WithHealth(30)));
        fixture.Structure.Refresh();

        ShipPropulsionStats damaged = component.GetPropulsionStats();
        Assert.Equal(30f, damaged.PowerOutput, 2);
        Assert.Equal(40f, damaged.PowerDemand, 3);
        Assert.Equal(0.75f, damaged.PowerAvailability, 2);
        Assert.Equal(180f, damaged.AvailableThrust, 2);
        Assert.Equal(45f, damaged.AvailableManeuveringTorque, 2);
    }

    [Fact]
    public void ShipStructureComponent_OnlyActiveThrustersConsumeAvailableReactorPower()
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml(CorePrototype);
        prototypes.LoadYaml(EnginePrototype);
        prototypes.LoadYaml(SideEnginePrototype);
        prototypes.LoadYaml(ReactorPrototype);
        prototypes.LoadYaml(BaseShipPrototype);
        prototypes.LoadYaml(ScoutPrototype);

        var factories = GameComponentFactories.CreateDefault();
        factories.ValidateAll(prototypes);
        var registry = BlockRegistry.Build(prototypes, factories);
        var structure = new BlockStructure("directional-power-test", 5, 5, 5, registry);
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X - 1, structure.Core.Y, structure.Core.Z, "block_engine"));
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X + 1, structure.Core.Y, structure.Core.Z, "block_side_engine"));
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X, structure.Core.Y + 1, structure.Core.Z, "block_reactor"));

        Block reactor = structure.Grid.GetBlock(
            structure.Core.X, structure.Core.Y + 1, structure.Core.Z);
        Assert.True(structure.Grid.SetBlock(
            structure.Core.X, structure.Core.Y + 1, structure.Core.Z,
            reactor.WithHealth(30)));
        structure.Refresh();

        var component = new ShipStructureComponent(structure);
        ShipPropulsionStats stats = component.GetPropulsionStats();
        Assert.Equal(0.75f, stats.PowerAvailability, 2);

        // Боковой двигатель установлен, но при продольной команде он не активен,
        // поэтому его 20 единиц потребления не отнимают мощность у кормового двигателя.
        Vector3 forwardThrust = component.GetAvailableThrust(-Vector3.UnitZ);
        Assert.Equal(0f, forwardThrust.X, 5);
        Assert.Equal(-120f, forwardThrust.Z, 3);
    }

    [Fact]
    public void ShipControlSystem_UsesInstalledThrustAndCurrentShipMass()
    {
        Fixture fixture = CreateFixture(engineCount: 2, includeReactor: true);
        var entities = new EntityManager(new EntityFactory(fixture.Prototypes, fixture.Factories));
        Entity ship = entities.Spawn("ship_scout");
        ship.SetComponent(new ShipStructureComponent(fixture.Structure));
        ship.GetComponent<ShipControlComponent>().SetInput(
            new ShipControlState(Throttle: 1f, Pitch: 0f, Yaw: 0f, Roll: 0f));

        new ShipControlSystem().Update(entities, 0.1f);

        PhysicsComponent physics = ship.GetComponent<PhysicsComponent>();
        Assert.Equal(fixture.Structure.Stats.TotalMass, physics.Mass, 4);
        Assert.True(physics.LinearVelocity.Z < 0f);
        Assert.True(physics.LinearVelocity.Length() > 0f);
    }

    [Fact]
    public void ShipStructureComponent_EnumeratesAllConfiguredActuatorRoles()
    {
        const string attitudePrototype = """
            id: block_attitude_thruster
            name: Двигатель ориентации
            components:
              - type: shipBlock
                properties:
                  mass: "1"
                  maxHealth: "12"
              - type: shipActuator
                properties:
                  role: "AttitudeThruster"
                  maxThrust: "18"
                  powerDraw: "5"
                  priority: "9"
            """;
        const string vectoringPrototype = """
            id: block_vectoring_engine
            name: Векторный двигатель
            components:
              - type: shipBlock
                properties:
                  mass: "2"
                  maxHealth: "18"
              - type: shipActuator
                properties:
                  role: "VectoringEngine"
                  maxThrust: "90"
                  maxGimbalAngleDegrees: "18"
                  powerDraw: "16"
                  priority: "7"
            """;
        const string brakePrototype = """
            id: block_brake_thruster
            name: Тормозной двигатель
            components:
              - type: shipBlock
                properties:
                  mass: "1.5"
                  maxHealth: "14"
              - type: shipActuator
                properties:
                  role: "BrakeThruster"
                  maxThrust: "60"
                  powerDraw: "9"
                  priority: "3"
            """;
        const string wheelPrototype = """
            id: block_reaction_wheel
            name: Маховик
            components:
              - type: shipBlock
                properties:
                  mass: "2"
                  maxHealth: "20"
              - type: shipActuator
                properties:
                  role: "ReactionWheel"
                  maxTorque: "25"
                  torqueDirection: "0,1,0"
                  maxAngularMomentum: "140"
                  powerDraw: "7"
                  priority: "7"
            """;
        const string maneuveringPrototype = """
            id: block_maneuvering_thruster
            name: Маневровый двигатель
            components:
              - type: shipBlock
                properties:
                  mass: "1.5"
                  maxHealth: "14"
              - type: shipActuator
                properties:
                  role: "ManeuveringThruster"
                  maxThrust: "36"
                  powerDraw: "8"
                  priority: "5"
            """;

        var prototypes = new PrototypeManager();
        prototypes.LoadYaml(CorePrototype);
        prototypes.LoadYaml(EnginePrototype);
        prototypes.LoadYaml(ReactorPrototype);
        prototypes.LoadYaml(BaseShipPrototype);
        prototypes.LoadYaml(ScoutPrototype);
        prototypes.LoadYaml(attitudePrototype);
        prototypes.LoadYaml(vectoringPrototype);
        prototypes.LoadYaml(brakePrototype);
        prototypes.LoadYaml(wheelPrototype);
        prototypes.LoadYaml(maneuveringPrototype);

        var factories = GameComponentFactories.CreateDefault();
        factories.ValidateAll(prototypes);
        var registry = BlockRegistry.Build(prototypes, factories);
        var structure = new BlockStructure("actuator-inventory-test", 7, 7, 7, registry);

        Assert.True(structure.PlaceBlockAt(
            structure.Core.X - 1, structure.Core.Y, structure.Core.Z, "block_engine"));
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X + 1, structure.Core.Y, structure.Core.Z, "block_maneuvering_thruster"));
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X, structure.Core.Y - 1, structure.Core.Z, "block_attitude_thruster"));
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X, structure.Core.Y + 1, structure.Core.Z, "block_vectoring_engine"));
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X, structure.Core.Y, structure.Core.Z - 1, "block_brake_thruster"));
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X, structure.Core.Y, structure.Core.Z + 1, "block_reaction_wheel"));
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X - 2, structure.Core.Y, structure.Core.Z, "block_reactor"));

        var component = new ShipStructureComponent(structure);
        IReadOnlyList<ShipActuatorInstance> actuators = component.GetActuators();

        Assert.Equal(6, actuators.Count);
        Assert.Same(actuators, component.GetActuators());
        for (int index = 1; index < actuators.Count; index++)
        {
            ShipActuatorInstance previous = actuators[index - 1];
            ShipActuatorInstance current = actuators[index];
            Assert.True(
                previous.Priority < current.Priority
                || (previous.Priority == current.Priority && previous.InstanceId <= current.InstanceId),
                $"Actuators must be cached in priority/ID order. Previous={previous}, current={current}.");
        }
        Assert.Contains(actuators, actuator => actuator.Role == ShipActuatorRole.MainEngine);
        Assert.Contains(actuators, actuator => actuator.Role == ShipActuatorRole.ManeuveringThruster);
        Assert.Contains(actuators, actuator => actuator.Role == ShipActuatorRole.AttitudeThruster);
        Assert.Contains(actuators, actuator => actuator.Role == ShipActuatorRole.VectoringEngine);
        Assert.Contains(actuators, actuator => actuator.Role == ShipActuatorRole.BrakeThruster);
        Assert.Contains(actuators, actuator => actuator.Role == ShipActuatorRole.ReactionWheel);

        ShipActuatorInstance vectoring = Assert.Single(
            actuators, actuator => actuator.Role == ShipActuatorRole.VectoringEngine);
        Assert.Equal(18f, vectoring.MaximumGimbalAngleDegrees);
        ShipActuatorInstance wheel = Assert.Single(
            actuators, actuator => actuator.Role == ShipActuatorRole.ReactionWheel);
        Assert.Equal(25f, wheel.MaximumTorque);
        Assert.Equal(140f, wheel.MaximumAngularMomentum);
        Assert.True(wheel.ProducesDirectTorque);
        Assert.False(wheel.SupportsDirectTranslation);

        // На текущем прямом канале перемещения включаются только основные и RCS-двигатели.
        // Ролевые тормозные/ориентационные модули попадут в последующий 6DOF allocator.
        Vector3 forwardThrust = component.GetAvailableThrust(-Vector3.UnitZ);
        Assert.Equal(-156f, forwardThrust.Z, 3);
    }

    [Fact]
    public void ShipStructureComponent_CalculatesTorqueFromOffCenterThruster()
    {
        Fixture fixture = CreateFixture(engineCount: 1, includeReactor: true);
        var component = new ShipStructureComponent(fixture.Structure);
        ushort engineId = fixture.Structure.Registry.Get("block_engine").Id;
        SpatialBlock engine = Assert.Single(
            fixture.Structure.SpatialBlocks, block => block.Block.Id == engineId);

        Vector3 expectedForce = -Vector3.UnitZ * 120f;
        Vector3 leverArm = engine.Geometry.Center - fixture.Structure.Stats.CenterOfMass;
        Vector3 expectedTorque = Vector3.Cross(leverArm, expectedForce);

        ShipThrustWrench wrench = component.GetAvailableThrustWrench(-Vector3.UnitZ);

        Assert.Equal(expectedForce.X, wrench.Force.X, 4);
        Assert.Equal(expectedForce.Y, wrench.Force.Y, 4);
        Assert.Equal(expectedForce.Z, wrench.Force.Z, 4);
        Assert.Equal(expectedTorque.X, wrench.Torque.X, 4);
        Assert.Equal(expectedTorque.Y, wrench.Torque.Y, 4);
        Assert.Equal(expectedTorque.Z, wrench.Torque.Z, 4);
        Assert.True(wrench.Torque.Length() > 0.1f);
    }

    [Fact]
    public void ShipStructureComponent_ThrustTorqueUsesSamePowerLimitAsLinearForce()
    {
        Fixture fixture = CreateFixture(engineCount: 1, includeReactor: true);
        Block reactor = fixture.Structure.Grid.GetBlock(
            fixture.ReactorPosition.X, fixture.ReactorPosition.Y, fixture.ReactorPosition.Z);
        Assert.True(fixture.Structure.Grid.SetBlock(
            fixture.ReactorPosition.X, fixture.ReactorPosition.Y, fixture.ReactorPosition.Z,
            reactor.WithHealth(10)));
        fixture.Structure.Refresh();

        var component = new ShipStructureComponent(fixture.Structure);
        ushort engineId = fixture.Structure.Registry.Get("block_engine").Id;
        SpatialBlock engine = Assert.Single(
            fixture.Structure.SpatialBlocks, block => block.Block.Id == engineId);

        Vector3 expectedForce = -Vector3.UnitZ * 60f;
        Vector3 leverArm = engine.Geometry.Center - fixture.Structure.Stats.CenterOfMass;
        Vector3 expectedTorque = Vector3.Cross(leverArm, expectedForce);
        ShipThrustWrench wrench = component.GetAvailableThrustWrench(-Vector3.UnitZ);

        Assert.Equal(expectedForce.X, wrench.Force.X, 4);
        Assert.Equal(expectedForce.Y, wrench.Force.Y, 4);
        Assert.Equal(expectedForce.Z, wrench.Force.Z, 4);
        Assert.Equal(expectedTorque.X, wrench.Torque.X, 4);
        Assert.Equal(expectedTorque.Y, wrench.Torque.Y, 4);
        Assert.Equal(expectedTorque.Z, wrench.Torque.Z, 4);
    }

    [Fact]
    public void ShipControlSystem_AppliesOffCenterThrusterTorqueThroughInertiaTensor()
    {
        Fixture fixture = CreateFixture(engineCount: 1, includeReactor: true);
        var structureComponent = new ShipStructureComponent(fixture.Structure);
        var inertia = fixture.Structure.Stats.InertiaTensor;
        var entities = new EntityManager(new EntityFactory(fixture.Prototypes, fixture.Factories));
        Entity ship = entities.Spawn("ship_scout");
        ship.SetComponent(structureComponent);

        ShipControlState input = new(Throttle: 1f, Pitch: 0f, Yaw: 0f, Roll: 0f);
        const float deltaSeconds = 0.001f;
        ShipThrustWrench wrench = structureComponent.SimulateActuators(
            input, Vector3.Zero, deltaSeconds, fixture.Structure.Stats.TotalMass);
        Assert.True(inertia.TrySolve(wrench.Torque, out Vector3 expectedLocalAngularAcceleration));
        Vector3 actuatorLimit = structureComponent.GetManeuveringStats().ControlAngularAcceleration * 0.15f;
        expectedLocalAngularAcceleration = Vector3.Clamp(
            expectedLocalAngularAcceleration, -actuatorLimit, actuatorLimit);
        Vector3 expectedAngularVelocity = expectedLocalAngularAcceleration * deltaSeconds;
        expectedAngularVelocity *= MathF.Exp(-ShipControlSystem.AngularDamping * deltaSeconds);

        ship.GetComponent<ShipControlComponent>().SetInput(input);
        new ShipControlSystem().Update(entities, deltaSeconds);

        Vector3 actual = ship.GetComponent<PhysicsComponent>().AngularVelocity;
        Assert.Equal(expectedAngularVelocity.X, actual.X, 5);
        Assert.Equal(expectedAngularVelocity.Y, actual.Y, 5);
        Assert.Equal(expectedAngularVelocity.Z, actual.Z, 5);
        Assert.True(actual.Length() > 1e-5f);
    }

    [Fact]
    public void ShipStructureComponent_SymmetricThrustersCancelLeverArmTorque()
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml(CorePrototype);
        prototypes.LoadYaml(EnginePrototype);
        prototypes.LoadYaml(ReactorPrototype);
        prototypes.LoadYaml(BaseShipPrototype);
        prototypes.LoadYaml(ScoutPrototype);

        var factories = GameComponentFactories.CreateDefault();
        factories.ValidateAll(prototypes);
        var registry = BlockRegistry.Build(prototypes, factories);
        var structure = new BlockStructure("symmetric-thrusters-test", 5, 5, 5, registry);

        Assert.True(structure.PlaceBlockAt(
            structure.Core.X - 1, structure.Core.Y, structure.Core.Z, "block_engine"));
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X + 1, structure.Core.Y, structure.Core.Z, "block_engine"));
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X, structure.Core.Y - 1, structure.Core.Z, "block_reactor"));
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X, structure.Core.Y + 1, structure.Core.Z, "block_reactor"));

        ShipThrustWrench wrench = new ShipStructureComponent(structure)
            .GetAvailableThrustWrench(-Vector3.UnitZ);

        Assert.Equal(0f, structure.Stats.CenterOfMass.X, 5);
        Assert.Equal(0f, structure.Stats.CenterOfMass.Y, 5);
        Assert.Equal(0f, structure.Stats.CenterOfMass.Z, 5);
        Assert.Equal(0f, wrench.Torque.X, 4);
        Assert.Equal(0f, wrench.Torque.Y, 4);
        Assert.Equal(0f, wrench.Torque.Z, 4);
        Assert.Equal(-240f, wrench.Force.Z, 3);
    }

    [Fact]
    public void ShipStructureComponent_ThrustIsLimitedToInstalledEngineDirection()
    {
        Fixture fixture = CreateFixture(engineCount: 1, includeReactor: true);
        var component = new ShipStructureComponent(fixture.Structure);

        Vector3 forward = component.GetAvailableThrust(-Vector3.UnitZ);
        Vector3 strafe = component.GetAvailableThrust(Vector3.UnitX);
        Vector3 reverse = component.GetAvailableThrust(Vector3.UnitZ);

        Assert.Equal(0f, forward.X, 5);
        Assert.Equal(0f, forward.Y, 5);
        Assert.Equal(-120f, forward.Z, 3);
        Assert.Equal(Vector3.Zero, strafe);
        Assert.Equal(Vector3.Zero, reverse);
    }

    [Fact]
    public void ShipControlSystem_UsesRotatedSpatialEngineDirection()
    {
        Fixture fixture = CreateFixture(engineCount: 0, includeReactor: true);
        Quaternion engineRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.PI / 2f);
        Vector3 expectedLocalDirection = Vector3.Normalize(
            Vector3.Transform(-Vector3.UnitZ, engineRotation));
        var engineGeometry = new BlockInstanceGeometry(
            fixture.Structure.CellToLocal(
                fixture.Structure.Core.X + 1,
                fixture.Structure.Core.Y,
                fixture.Structure.Core.Z),
            BlockDimensions.Unit,
            engineRotation);
        var enginePlacement = new SpatialBlockPlacement(
            fixture.Structure.Registry.Get("block_engine").Id,
            engineGeometry);

        Assert.True(fixture.Structure.TryPlaceSpatialBlocks([enginePlacement], out _));

        var structureComponent = new ShipStructureComponent(fixture.Structure);
        ushort engineId = fixture.Structure.Registry.Get("block_engine").Id;
        SpatialBlock engine = Assert.Single(
            fixture.Structure.SpatialBlocks, block => block.Block.Id == engineId);
        Vector3 expectedForce = expectedLocalDirection * 120f;
        Vector3 expectedTorque = Vector3.Cross(
            engine.Geometry.Center - fixture.Structure.Stats.CenterOfMass,
            expectedForce);
        ShipThrustWrench wrench = structureComponent.GetAvailableThrustWrench(expectedLocalDirection);
        Assert.Equal(expectedTorque.X, wrench.Torque.X, 4);
        Assert.Equal(expectedTorque.Y, wrench.Torque.Y, 4);
        Assert.Equal(expectedTorque.Z, wrench.Torque.Z, 4);

        var entities = new EntityManager(new EntityFactory(fixture.Prototypes, fixture.Factories));
        Entity ship = entities.Spawn("ship_scout");
        ship.SetComponent(structureComponent);
        ship.GetComponent<ShipControlComponent>().SetInput(new ShipControlState(
            Throttle: -expectedLocalDirection.Z,
            Pitch: 0f,
            Yaw: 0f,
            Roll: 0f,
            Strafe: expectedLocalDirection.X));

        new ShipControlSystem().Update(entities, 0.1f);

        Vector3 actualVelocity = ship.GetComponent<PhysicsComponent>().LinearVelocity;
        Assert.True(actualVelocity.Length() > 0f);
        Assert.True(Vector3.Dot(Vector3.Normalize(actualVelocity), expectedLocalDirection) > 0.999f);
    }

    [Fact]
    public void ShipControlSystem_UsesVerticalInputForRotatedLiftEngine()
    {
        Fixture fixture = CreateFixture(engineCount: 0, includeReactor: true);
        Quaternion engineRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2f);
        Vector3 expectedLocalDirection = Vector3.Normalize(
            Vector3.Transform(-Vector3.UnitZ, engineRotation));
        var engineGeometry = new BlockInstanceGeometry(
            fixture.Structure.CellToLocal(
                fixture.Structure.Core.X + 1,
                fixture.Structure.Core.Y,
                fixture.Structure.Core.Z),
            BlockDimensions.Unit,
            engineRotation);
        var enginePlacement = new SpatialBlockPlacement(
            fixture.Structure.Registry.Get("block_engine").Id,
            engineGeometry);

        Assert.True(fixture.Structure.TryPlaceSpatialBlocks([enginePlacement], out _));
        var entities = new EntityManager(new EntityFactory(fixture.Prototypes, fixture.Factories));
        Entity ship = entities.Spawn("ship_scout");
        ship.SetComponent(new ShipStructureComponent(fixture.Structure));
        ship.GetComponent<ShipControlComponent>().SetInput(new ShipControlState(
            Throttle: 0f, Pitch: 0f, Yaw: 0f, Roll: 0f, Vertical: 1f));

        new ShipControlSystem().Update(entities, 0.1f);

        Vector3 velocity = ship.GetComponent<PhysicsComponent>().LinearVelocity;
        Assert.True(expectedLocalDirection.Y > 0.999f);
        Assert.True(velocity.Y > 0f);
        Assert.Equal(0f, velocity.X, 5);
        Assert.Equal(0f, velocity.Z, 5);
    }

    [Fact]
    public void ShipStructureComponent_DamagedEngineLosesDirectionalThrust()
    {
        Fixture fixture = CreateFixture(engineCount: 1, includeReactor: true);
        var component = new ShipStructureComponent(fixture.Structure);
        int engineX = fixture.Structure.Core.X - 1;
        Block engine = fixture.Structure.Grid.GetBlock(
            engineX, fixture.Structure.Core.Y, fixture.Structure.Core.Z);

        Assert.True(fixture.Structure.Grid.SetBlock(
            engineX, fixture.Structure.Core.Y, fixture.Structure.Core.Z,
            engine.WithHealth(10)));
        fixture.Structure.Refresh();

        Vector3 thrust = component.GetAvailableThrust(-Vector3.UnitZ);
        Assert.Equal(-60f, thrust.Z, 3);
        Assert.Equal(0f, thrust.X, 5);
    }

    [Fact]
    public void ShipControlSystem_UsesFullStructureInertiaTensorForRotation()
    {
        Fixture fixture = CreateFixture(engineCount: 2, includeReactor: true);
        var entities = new EntityManager(new EntityFactory(fixture.Prototypes, fixture.Factories));
        Entity ship = entities.Spawn("ship_scout");
        var structureComponent = new ShipStructureComponent(fixture.Structure);
        ship.SetComponent(structureComponent);

        TransformComponent transform = ship.GetComponent<TransformComponent>();
        transform.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.35f);

        Vector3 localAngularAcceleration = new(
            0f,
            structureComponent.GetManeuveringStats().ControlAngularAcceleration.Y,
            0f);

        const float deltaSeconds = 0.001f;
        Vector3 expectedLocalAngularVelocity = localAngularAcceleration * deltaSeconds;
        expectedLocalAngularVelocity *= MathF.Exp(-ShipControlSystem.AngularDamping * deltaSeconds);

        ship.GetComponent<ShipControlComponent>().SetInput(
            new ShipControlState(Throttle: 0f, Pitch: 0f, Yaw: 1f, Roll: 0f));

        new ShipControlSystem().Update(entities, deltaSeconds);

        Vector3 actual = ship.GetComponent<PhysicsComponent>().AngularVelocity;
        Vector3 actualLocal = Vector3.Transform(actual, Quaternion.Inverse(transform.Rotation));
        Vector3 allowedActuatorDelta = structureComponent.GetManeuveringStats().ControlAngularAcceleration
            * (0.15f * deltaSeconds * MathF.Exp(-ShipControlSystem.AngularDamping * deltaSeconds));
        Vector3 difference = Vector3.Abs(actualLocal - expectedLocalAngularVelocity);

        // Основной поворот задаётся корпусом. Фактические двигатели могут отклонить
        // результат только в пределах 15% от размерного ускорения по каждой оси.
        Assert.True(difference.X <= allowedActuatorDelta.X + 1e-6f);
        Assert.True(difference.Y <= allowedActuatorDelta.Y + 1e-6f);
        Assert.True(difference.Z <= allowedActuatorDelta.Z + 1e-6f);
        Assert.True(actual.Length() > 0f);
        Assert.NotEqual(Vector3.UnitY, Vector3.Normalize(actual));
    }

    [Fact]
    public void ShipControlSystem_ModelsGyroscopicPrecessionWithoutAppliedTorque()
    {
        Fixture fixture = CreateFixture(engineCount: 2, includeReactor: true);
        var entities = new EntityManager(new EntityFactory(fixture.Prototypes, fixture.Factories));
        Entity ship = entities.Spawn("ship_scout");
        ship.SetComponent(new ShipStructureComponent(fixture.Structure));

        TransformComponent transform = ship.GetComponent<TransformComponent>();
        transform.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.35f);

        Vector3 initialLocalAngularVelocity = new(0.35f, 0.55f, 0.2f);
        PhysicsComponent physics = ship.GetComponent<PhysicsComponent>();
        physics.AngularVelocity = Vector3.Transform(initialLocalAngularVelocity, transform.Rotation);

        var inertia = fixture.Structure.Stats.InertiaTensor;
        Assert.True(inertia.TryMultiply(initialLocalAngularVelocity, out Vector3 initialAngularMomentum));
        Vector3 gyroscopicTorque = Vector3.Cross(initialLocalAngularVelocity, initialAngularMomentum);
        Assert.True(gyroscopicTorque.Length() > 1e-3f);
        Assert.True(inertia.TrySolve(-gyroscopicTorque, out Vector3 expectedLocalAngularAcceleration));

        const float deltaSeconds = 0.02f;
        Vector3 expectedLocalAngularVelocity =
            initialLocalAngularVelocity + expectedLocalAngularAcceleration * deltaSeconds;
        Vector3 expectedWorldAngularVelocity = Vector3.Transform(
            expectedLocalAngularVelocity, transform.Rotation);
        expectedWorldAngularVelocity *= MathF.Exp(-ShipControlSystem.AngularDamping * deltaSeconds);

        ship.GetComponent<ShipControlComponent>().SetInput(ShipControlState.Neutral);
        new ShipControlSystem().Update(entities, deltaSeconds);

        Assert.Equal(expectedWorldAngularVelocity.X, physics.AngularVelocity.X, 5);
        Assert.Equal(expectedWorldAngularVelocity.Y, physics.AngularVelocity.Y, 5);
        Assert.Equal(expectedWorldAngularVelocity.Z, physics.AngularVelocity.Z, 5);

        Vector3 dampingOnly = Vector3.Transform(
            initialLocalAngularVelocity, transform.Rotation)
            * MathF.Exp(-ShipControlSystem.AngularDamping * deltaSeconds);
        Assert.True(Vector3.Distance(physics.AngularVelocity, dampingOnly) > 1e-5f);
    }

    [Fact]
    public void ShipControlSystem_EngineWithoutReactorProducesNoPoweredThrust()
    {
        Fixture fixture = CreateFixture(engineCount: 1, includeReactor: false);
        var entities = new EntityManager(new EntityFactory(fixture.Prototypes, fixture.Factories));
        Entity ship = entities.Spawn("ship_scout");
        ship.SetComponent(new ShipStructureComponent(fixture.Structure));
        ship.GetComponent<ShipControlComponent>().SetInput(
            new ShipControlState(Throttle: 1f, Pitch: 0f, Yaw: 0f, Roll: 0f));

        new ShipControlSystem().Update(entities, 0.1f);

        PhysicsComponent physics = ship.GetComponent<PhysicsComponent>();
        Assert.Equal(0f, physics.LinearVelocity.Length(), 5);
        Assert.Equal(0f, ship.GetComponent<ShipStructureComponent>()
            .GetPropulsionStats().AvailableThrust, 5);
    }

    private static Fixture CreateFixture(int engineCount, bool includeReactor)
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml(CorePrototype);
        prototypes.LoadYaml(EnginePrototype);
        prototypes.LoadYaml(ReactorPrototype);
        prototypes.LoadYaml(BaseShipPrototype);
        prototypes.LoadYaml(ScoutPrototype);

        var factories = GameComponentFactories.CreateDefault();
        factories.ValidateAll(prototypes);
        var registry = BlockRegistry.Build(prototypes, factories);
        var structure = new BlockStructure("propulsion-test", 5, 5, 5, registry);

        for (int i = 0; i < engineCount; i++)
        {
            int x = structure.Core.X + (i == 0 ? -1 : 1);
            Assert.True(structure.PlaceBlockAt(x, structure.Core.Y, structure.Core.Z, "block_engine"));
        }

        (int X, int Y, int Z) reactorPosition = default;
        if (includeReactor)
        {
            reactorPosition = (structure.Core.X, structure.Core.Y + 1, structure.Core.Z);
            Assert.True(structure.PlaceBlockAt(
                reactorPosition.X,
                reactorPosition.Y,
                reactorPosition.Z,
                "block_reactor"));
        }

        return new Fixture(prototypes, factories, structure, reactorPosition);
    }

    private sealed record Fixture(
        PrototypeManager Prototypes,
        ComponentFactoryRegistry Factories,
        BlockStructure Structure,
        (int X, int Y, int Z) ReactorPosition);
}
