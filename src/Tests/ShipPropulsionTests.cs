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
    public void ShipStructureComponent_CalculatesTorqueFromOffCenterThruster()
    {
        Fixture fixture = CreateFixture(engineCount: 1, includeReactor: true);
        var component = new ShipStructureComponent(fixture.Structure);
        ushort engineId = fixture.Structure.Registry.Get("block_engine").Id;
        SpatialBlock engine = Assert.Single(
            fixture.Structure.SpatialBlocks.Where(block => block.Block.Id == engineId));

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
            fixture.Structure.SpatialBlocks.Where(block => block.Block.Id == engineId));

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
        ShipThrustWrench wrench = structureComponent.GetAvailableThrustWrench(-Vector3.UnitZ);
        var inertia = fixture.Structure.Stats.InertiaTensor;
        Assert.True(inertia.TrySolve(wrench.Torque, out Vector3 expectedLocalAngularAcceleration));

        var entities = new EntityManager(new EntityFactory(fixture.Prototypes, fixture.Factories));
        Entity ship = entities.Spawn("ship_scout");
        ship.SetComponent(structureComponent);
        ship.GetComponent<ShipControlComponent>().SetInput(
            new ShipControlState(Throttle: 1f, Pitch: 0f, Yaw: 0f, Roll: 0f));

        const float deltaSeconds = 0.001f;
        Vector3 expectedAngularVelocity = expectedLocalAngularAcceleration * deltaSeconds;
        expectedAngularVelocity *= MathF.Exp(-ShipControlSystem.AngularDamping * deltaSeconds);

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
            fixture.Structure.SpatialBlocks.Where(block => block.Block.Id == engineId));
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
        ship.SetComponent(new ShipStructureComponent(fixture.Structure));

        TransformComponent transform = ship.GetComponent<TransformComponent>();
        transform.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.35f);

        ShipPropulsionStats propulsion = ship.GetComponent<ShipStructureComponent>().GetPropulsionStats();
        Vector3 localTorque = Vector3.UnitY * propulsion.AvailableManeuveringTorque;
        Assert.True(fixture.Structure.Stats.InertiaTensor.TrySolve(
            localTorque, out Vector3 localAngularAcceleration));

        const float deltaSeconds = 0.001f;
        Vector3 expectedWorldAcceleration = Vector3.Transform(
            localAngularAcceleration, transform.Rotation);
        Vector3 expectedAngularVelocity = expectedWorldAcceleration * deltaSeconds;
        expectedAngularVelocity *= MathF.Exp(-ShipControlSystem.AngularDamping * deltaSeconds);

        ship.GetComponent<ShipControlComponent>().SetInput(
            new ShipControlState(Throttle: 0f, Pitch: 0f, Yaw: 1f, Roll: 0f));

        new ShipControlSystem().Update(entities, deltaSeconds);

        Vector3 actual = ship.GetComponent<PhysicsComponent>().AngularVelocity;
        Assert.Equal(expectedAngularVelocity.X, actual.X, 5);
        Assert.Equal(expectedAngularVelocity.Y, actual.Y, 5);
        Assert.Equal(expectedAngularVelocity.Z, actual.Z, 5);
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
