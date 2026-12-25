using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Engine.Entities;
using Engine.Prototypes;
using Engine.Structures;
using GameShared.Components;
using GameShared.Content;
using GameShared.Networking;
using GameShared.Systems;
using Xunit;

namespace Starforge.Tests;

public sealed class EntityRuntimeTests
{
    [Fact]
    public void ComponentLifecyclePolicies_AreExplicitForEveryProductionComponent()
    {
        Assembly[] assemblies =
        [
            typeof(Entity).Assembly,
            typeof(AsteroidComponent).Assembly,
            typeof(DeveloperSpawnedEntityComponent).Assembly
        ];

        Type[] componentTypes = assemblies
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type =>
                type.IsClass
                && !type.IsAbstract
                && typeof(IComponent).IsAssignableFrom(type))
            .Distinct()
            .ToArray();

        Assert.NotEmpty(componentTypes);
        foreach (Type componentType in componentTypes)
        {
            ComponentLifecycleAttribute? lifecycle =
                Attribute.GetCustomAttribute(componentType, typeof(ComponentLifecycleAttribute))
                    as ComponentLifecycleAttribute;
            Assert.True(
                lifecycle is not null,
                $"Компонент {componentType.FullName} должен объявлять ComponentLifecycleAttribute.");
            Assert.NotEqual(ComponentLifecyclePolicy.None, lifecycle!.Policy);
        }

        AssertPolicy<TransformComponent>(
            ComponentLifecyclePolicy.Prototype
            | ComponentLifecyclePolicy.Replicated
            | ComponentLifecyclePolicy.Persisted);
        AssertPolicy<ShipBlockComponent>(ComponentLifecyclePolicy.Prototype);
        AssertPolicy<ShipActuatorComponent>(ComponentLifecyclePolicy.Prototype);
        AssertPolicy<DynamicColliderComponent>(ComponentLifecyclePolicy.Prototype);
        AssertPolicy<PhysicsComponent>(
            ComponentLifecyclePolicy.Prototype | ComponentLifecyclePolicy.Persisted);
        AssertPolicy<ShipControlComponent>(
            ComponentLifecyclePolicy.Prototype | ComponentLifecyclePolicy.Persisted);
        AssertPolicy<ShipStructureComponent>(
            ComponentLifecyclePolicy.Replicated | ComponentLifecyclePolicy.Persisted);
        AssertPolicy<ShipOwnershipComponent>(ComponentLifecyclePolicy.Persisted);
        AssertPolicy<PersistentEntityIdComponent>(ComponentLifecyclePolicy.Persisted);
        AssertPolicy<AsteroidComponent>(ComponentLifecyclePolicy.Persisted);
        AssertPolicy<ShipCargoComponent>(
            ComponentLifecyclePolicy.Replicated | ComponentLifecyclePolicy.Persisted);
        AssertPolicy<StationStorageComponent>(
            ComponentLifecyclePolicy.Prototype
            | ComponentLifecyclePolicy.Replicated
            | ComponentLifecyclePolicy.Persisted);
        AssertPolicy<SectorComponent>(ComponentLifecyclePolicy.Derived);
        AssertPolicy<DeveloperSpawnedEntityComponent>(ComponentLifecyclePolicy.Transient);
    }

    private static void AssertPolicy<TComponent>(ComponentLifecyclePolicy expected)
        where TComponent : class, IComponent
    {
        ComponentLifecycleAttribute? lifecycle =
            Attribute.GetCustomAttribute(typeof(TComponent), typeof(ComponentLifecycleAttribute))
                as ComponentLifecycleAttribute;
        Assert.NotNull(lifecycle);
        Assert.Equal(expected, lifecycle.Policy);
    }

    [Fact]
    public void ShipControlSystem_FreezesDestroyedShipAndClearsInput()
    {
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        Entity ship = entities.Spawn("ship_scout");
        var structure = new BlockStructure("Destroyed test ship", 5, 5, 5, content.Blocks);
        ship.SetComponent(new ShipStructureComponent(structure));

        PhysicsComponent physics = ship.GetComponent<PhysicsComponent>();
        physics.LinearVelocity = new Vector3(4f, -2f, 1f);
        physics.AngularVelocity = new Vector3(0.5f, 0.25f, -0.75f);
        ShipControlComponent control = ship.GetComponent<ShipControlComponent>();
        control.SetInput(new ShipControlState(Throttle: 1f, Pitch: 0.5f, Yaw: -0.25f, Roll: 0.75f));

        Vector3 coreCenter = structure.CellToLocal(structure.Core.X, structure.Core.Y, structure.Core.Z);
        Assert.Equal(
            DamageOutcome.Destroyed,
            structure.DamageBlockFromRayScalar(
                coreCenter - Vector3.UnitX * 2f, Vector3.UnitX, 4f, 1000f, out _));
        Assert.True(structure.IsDestroyed);

        new ShipControlSystem().Update(entities, 1f / 60f);

        Assert.Equal(ShipControlState.Neutral, control.Input);
        Assert.Equal(Vector3.Zero, physics.LinearVelocity);
        Assert.Equal(Vector3.Zero, physics.AngularVelocity);
    }

    private const string BaseShipYaml = """
        id: base_ship
        abstract: true
        name: Базовый корабль
        components:
          - type: transform
            properties:
              position: "1,2,3"
              rotation: "0,0,0"
              scale: "1,1,1"
          - type: physics
            properties:
              mass: "100"
              linearVelocity: "2,0,0"
              angularVelocity: "0,0,0"
          - type: shipControl
        """;

    private const string ScoutYaml = """
        id: ship_scout
        parent: base_ship
        name: Разведывательный корабль
        """;

    private static (PrototypeManager Prototypes, ComponentFactoryRegistry Factories) CreateContent()
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml(BaseShipYaml);
        prototypes.LoadYaml(ScoutYaml);

        var factories = GameComponentFactories.CreateDefault();
        factories.ValidateAll(prototypes);
        return (prototypes, factories);
    }

    [Fact]
    public void EntityManager_SpawnsInheritedPrototypeAndSupportsQueries()
    {
        var (prototypes, factories) = CreateContent();
        var manager = new EntityManager(new EntityFactory(prototypes, factories));

        Entity scout = manager.Spawn("ship_scout");

        Assert.Equal("ship_scout", scout.PrototypeId);
        Assert.Equal("Разведывательный корабль", scout.Name);
        Assert.Equal(new Vector3(1f, 2f, 3f), scout.GetComponent<TransformComponent>().Position);
        Assert.Single(manager.Query<TransformComponent, PhysicsComponent>());
        Assert.Same(scout, manager.Get(scout.Id));
        Assert.True(manager.TryGet(scout.Id, out Entity? found));
        Assert.Same(scout, found);
        Assert.Equal(1, manager.Count);
    }

    [Fact]
    public void EntityManager_SharedGameplayWorldCanHoldAndSimulateSeveralPlayers()
    {
        var (prototypes, factories) = CreateContent();
        var manager = new EntityManager(new EntityFactory(prototypes, factories));
        Entity firstPlayer = manager.Spawn("ship_scout");
        Entity secondPlayer = manager.Spawn("ship_scout");
        firstPlayer.GetComponent<TransformComponent>().Position = Vector3.Zero;
        secondPlayer.GetComponent<TransformComponent>().Position = new Vector3(10f, 0f, 0f);

        var runner = new EntitySystemRunner();
        runner.Add(new KinematicMovementSystem());
        runner.Update(manager, 0.5f);

        Assert.Equal(2, manager.Count);
        Assert.Equal(2, manager.Query<TransformComponent, PhysicsComponent>().Count());
        Assert.Equal(new Vector3(1f, 0f, 0f), firstPlayer.GetComponent<TransformComponent>().Position);
        Assert.Equal(new Vector3(11f, 0f, 0f), secondPlayer.GetComponent<TransformComponent>().Position);

        Assert.True(manager.Remove(firstPlayer.Id));
        Assert.False(manager.TryGet(firstPlayer.Id, out _));
        Assert.Same(secondPlayer, manager.Get(secondPlayer.Id));
        Assert.Single(manager.Query<TransformComponent, PhysicsComponent>());
    }

    [Fact]
    public void EntityManager_TransfersEntityBetweenWorldsWithoutChangingItsIdentityOrComponents()
    {
        var (prototypes, factories) = CreateContent();
        var factory = new EntityFactory(prototypes, factories);
        var source = new EntityManager(factory);
        var destination = new EntityManager(factory);
        Entity scout = source.Spawn("ship_scout");
        TransformComponent transform = scout.GetComponent<TransformComponent>();
        PhysicsComponent physics = scout.GetComponent<PhysicsComponent>();
        transform.Position = new Vector3(150f, -25f, 90f);
        physics.LinearVelocity = new Vector3(3f, 1f, -2f);
        long id = scout.Id;

        Assert.True(source.TryTransferTo(destination, id));

        Assert.False(source.TryGet(id, out _));
        Assert.True(destination.TryGet(id, out Entity? transferred));
        Assert.Same(scout, transferred);
        Assert.Equal(id, transferred!.Id);
        Assert.Same(transform, transferred.GetComponent<TransformComponent>());
        Assert.Same(physics, transferred.GetComponent<PhysicsComponent>());
        Assert.Equal(new Vector3(150f, -25f, 90f), transferred.GetComponent<TransformComponent>().Position);
        Assert.Equal(new Vector3(3f, 1f, -2f), transferred.GetComponent<PhysicsComponent>().LinearVelocity);
        Assert.False(source.TryTransferTo(destination, id));
        Assert.Equal(0, source.Count);
        Assert.Equal(1, destination.Count);
    }

    [Fact]
    public void EntityManager_TransferRequiresSharedFactory()
    {
        var (prototypes, factories) = CreateContent();
        var source = new EntityManager(new EntityFactory(prototypes, factories));
        var destination = new EntityManager(new EntityFactory(prototypes, factories));
        Entity scout = source.Spawn("ship_scout");

        Assert.Throws<InvalidOperationException>(() => source.TryTransferTo(destination, scout.Id));
    }

    [Fact]
    public void EntityManager_InstancesKeepEntitiesIsolated()
    {
        var (prototypes, factories) = CreateContent();
        var factory = new EntityFactory(prototypes, factories);
        var firstWorld = new EntityManager(factory);
        var secondWorld = new EntityManager(factory);

        Entity firstScout = firstWorld.Spawn("ship_scout");
        Entity secondScout = secondWorld.Spawn("ship_scout");

        Assert.NotEqual(firstScout.Id, secondScout.Id);
        Assert.Equal(1, firstWorld.Count);
        Assert.Equal(1, secondWorld.Count);
        Assert.True(firstWorld.TryGet(firstScout.Id, out _));
        Assert.False(secondWorld.TryGet(firstScout.Id, out _));
        Assert.True(secondWorld.TryGet(secondScout.Id, out _));
        Assert.False(firstWorld.TryGet(secondScout.Id, out _));
    }

    [Fact]
    public void EntitySystemRunner_DefersSpawnAndRemoveUntilStepEnds()
    {
        var (prototypes, factories) = CreateContent();
        var manager = new EntityManager(new EntityFactory(prototypes, factories));
        Entity initial = manager.Spawn("ship_scout");
        Entity? spawned = null;

        var runner = new EntitySystemRunner();
        runner.Add(new MutatingEntitySystem((world, entity) =>
        {
            spawned = world.Spawn("ship_scout");
            Assert.False(world.TryGet(spawned.Id, out _));
            Assert.True(world.Remove(entity.Id));
            Assert.False(world.TryGet(entity.Id, out _));
            Assert.Empty(world.Query<TransformComponent, PhysicsComponent>());
        }));

        runner.Update(manager, 1f);

        Assert.Equal(1, manager.Count);
        Assert.False(manager.TryGet(initial.Id, out _));
        Assert.NotNull(spawned);
        Assert.Same(spawned, manager.Get(spawned!.Id));
    }

    [Fact]
    public void EntitySystemRunner_CanCancelSpawnBeforeCommit()
    {
        var (prototypes, factories) = CreateContent();
        var manager = new EntityManager(new EntityFactory(prototypes, factories));
        Entity initial = manager.Spawn("ship_scout");
        Entity? spawned = null;

        var runner = new EntitySystemRunner();
        runner.Add(new MutatingEntitySystem((world, _) =>
        {
            spawned = world.Spawn("ship_scout");
            Assert.True(world.Remove(spawned.Id));
            Assert.Equal(1, world.Count);
        }));

        runner.Update(manager, 1f);

        Assert.Equal(1, manager.Count);
        Assert.Same(initial, manager.Get(initial.Id));
        Assert.NotNull(spawned);
        Assert.False(manager.TryGet(spawned!.Id, out _));
    }

    [Fact]
    public void EntitySystemRunner_AppliesDeferredChangesWhenSystemThrows()
    {
        var (prototypes, factories) = CreateContent();
        var manager = new EntityManager(new EntityFactory(prototypes, factories));
        Entity initial = manager.Spawn("ship_scout");
        var runner = new EntitySystemRunner();
        Entity? spawned = null;

        runner.Add(new MutatingEntitySystem((world, _) =>
        {
            spawned = world.Spawn("ship_scout");
            throw new InvalidOperationException("test failure");
        }));

        Assert.Throws<InvalidOperationException>(() => runner.Update(manager, 1f));
        Assert.NotNull(spawned);
        Assert.Same(spawned, manager.Get(spawned!.Id));
        Assert.Equal(2, manager.Count);
        Assert.Same(initial, manager.Get(initial.Id));
    }

    [Fact]
    public void EntityManager_RejectsAbstractPrototypeAndRemovesEntities()
    {
        var (prototypes, factories) = CreateContent();
        var manager = new EntityManager(new EntityFactory(prototypes, factories));

        Assert.Throws<InvalidOperationException>(() => manager.Spawn("base_ship"));

        Entity scout = manager.Spawn("ship_scout");
        Assert.True(manager.Remove(scout.Id));
        Assert.False(manager.Remove(scout.Id));
        Assert.False(manager.TryGet(scout.Id, out _));
        Assert.Empty(manager.All);
    }

    [Fact]
    public void KinematicMovementSystem_AdvancesPosition()
    {
        var (prototypes, factories) = CreateContent();
        var manager = new EntityManager(new EntityFactory(prototypes, factories));
        Entity scout = manager.Spawn("ship_scout");

        var runner = new EntitySystemRunner();
        runner.Add(new KinematicMovementSystem());
        runner.Update(manager, 0.5f);

        Assert.Equal(new Vector3(2f, 2f, 3f), scout.GetComponent<TransformComponent>().Position);
    }

    [Fact]
    public void GameComponentFactories_AcceptsCustomComponentRegistration()
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml("""
            id: mod_entity
            components:
              - type: marker
            """);

        var factories = GameComponentFactories.CreateDefault(registry =>
            registry.Register("marker", _ => new MarkerComponent()));

        factories.ValidateAll(prototypes);
        var entity = new EntityFactory(prototypes, factories).Create("mod_entity");

        Assert.True(entity.HasComponent<MarkerComponent>());
    }



    [Fact]
    public void ShipControlSystem_AppliesThrustAndAngularAcceleration()
    {
        var (prototypes, factories) = CreateContent();
        var manager = new EntityManager(new EntityFactory(prototypes, factories));
        Entity scout = manager.Spawn("ship_scout");
        scout.GetComponent<ShipControlComponent>().SetInput(
            new ShipControlState(1f, 0f, 1f, 0f));

        var runner = new EntitySystemRunner();
        runner.Add(new ShipControlSystem());
        runner.Add(new KinematicMovementSystem());
        runner.Update(manager, 0.5f);

        PhysicsComponent physics = scout.GetComponent<PhysicsComponent>();
        TransformComponent transform = scout.GetComponent<TransformComponent>();

        Assert.True(physics.LinearVelocity.Z < 0f);
        Assert.InRange(MathF.Abs(physics.LinearVelocity.Z), 3f, ShipControlSystem.MaximumForwardSpeed);
        Assert.True(physics.AngularVelocity.Y > 0f);
        Assert.True(physics.AngularVelocity.Length() <= ShipControlSystem.MaximumAngularSpeed);
        Assert.NotEqual(Quaternion.Identity, transform.Rotation);
        Assert.True(transform.Position.Z < 3f);
    }

    [Fact]
    public void ShipControlSystem_AppliesStrafeWithoutRotatingTheShip()
    {
        var (prototypes, factories) = CreateContent();
        var manager = new EntityManager(new EntityFactory(prototypes, factories));
        Entity scout = manager.Spawn("ship_scout");
        PhysicsComponent physics = scout.GetComponent<PhysicsComponent>();
        physics.LinearVelocity = Vector3.Zero;
        physics.AngularVelocity = Vector3.Zero;
        scout.GetComponent<ShipControlComponent>().SetInput(
            new ShipControlState(0f, 0f, 0f, 0f, Strafe: 1f));

        var runner = new EntitySystemRunner();
        runner.Add(new ShipControlSystem());
        runner.Add(new KinematicMovementSystem());
        runner.Update(manager, 0.5f);

        TransformComponent transform = scout.GetComponent<TransformComponent>();
        Assert.True(physics.LinearVelocity.X > 0f);
        Assert.Equal(0f, physics.LinearVelocity.Z, 5);
        Assert.True(transform.Position.X > 1f);
        Assert.Equal(3f, transform.Position.Z, 5);
        Assert.Equal(Quaternion.Identity, transform.Rotation);
    }

    [Fact]
    public void ShipControlSystem_NormalizesDiagonalTranslationPower()
    {
        var (prototypes, factories) = CreateContent();
        var manager = new EntityManager(new EntityFactory(prototypes, factories));
        Entity forward = manager.Spawn("ship_scout");
        Entity diagonal = manager.Spawn("ship_scout");

        forward.GetComponent<PhysicsComponent>().LinearVelocity = Vector3.Zero;
        diagonal.GetComponent<PhysicsComponent>().LinearVelocity = Vector3.Zero;
        forward.GetComponent<ShipControlComponent>().SetInput(
            new ShipControlState(Throttle: 1f, Pitch: 0f, Yaw: 0f, Roll: 0f));
        diagonal.GetComponent<ShipControlComponent>().SetInput(
            new ShipControlState(Throttle: 1f, Pitch: 0f, Yaw: 0f, Roll: 0f, Strafe: 1f));

        var runner = new EntitySystemRunner();
        runner.Add(new ShipControlSystem());
        runner.Update(manager, 0.25f);

        float forwardSpeed = forward.GetComponent<PhysicsComponent>().LinearVelocity.Length();
        float diagonalSpeed = diagonal.GetComponent<PhysicsComponent>().LinearVelocity.Length();
        Assert.Equal(forwardSpeed, diagonalSpeed, 5);
    }

    [Fact]
    public void ShipControlSystem_AppliesReverseThrust()
    {
        var (prototypes, factories) = CreateContent();
        var manager = new EntityManager(new EntityFactory(prototypes, factories));
        Entity scout = manager.Spawn("ship_scout");
        scout.GetComponent<ShipControlComponent>().SetInput(
            new ShipControlState(-1f, 0f, 0f, 0f));

        var runner = new EntitySystemRunner();
        runner.Add(new ShipControlSystem());
        runner.Add(new KinematicMovementSystem());
        runner.Update(manager, 0.5f);

        PhysicsComponent physics = scout.GetComponent<PhysicsComponent>();
        TransformComponent transform = scout.GetComponent<TransformComponent>();

        Assert.True(physics.LinearVelocity.Z > 0f);
        Assert.True(transform.Position.Z > 3f);
        Assert.Equal(Quaternion.Identity, transform.Rotation);
    }

    [Fact]
    public void ShipControlSystem_PreservesInertiaAfterInputIsReleased()
    {
        var (prototypes, factories) = CreateContent();
        var manager = new EntityManager(new EntityFactory(prototypes, factories));
        Entity scout = manager.Spawn("ship_scout");
        ShipControlComponent control = scout.GetComponent<ShipControlComponent>();

        var runner = new EntitySystemRunner();
        runner.Add(new ShipControlSystem());

        control.SetInput(new ShipControlState(1f, 0f, 0f, 0f));
        runner.Update(manager, 0.5f);
        float speedWhileThrusting = scout.GetComponent<PhysicsComponent>().LinearVelocity.Length();

        control.SetInput(ShipControlState.Neutral);
        runner.Update(manager, 0.5f);
        float speedAfterRelease = scout.GetComponent<PhysicsComponent>().LinearVelocity.Length();

        Assert.True(speedAfterRelease > 0f);
        Assert.True(speedAfterRelease < speedWhileThrusting);
    }

    [Fact]
    public void ClientShipInput_RoundTripsThroughJson()
    {
        var message = new ClientShipInput(
            NetworkMessageTypes.ShipInput,
            17,
            new ShipControlState(1f, -0.5f, 0.25f, -1f, Strafe: 0.6f, Vertical: 0.4f));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        string json = JsonSerializer.Serialize(message, options);
        ClientShipInput restored = JsonSerializer.Deserialize<ClientShipInput>(json, options)!;

        Assert.Equal(message, restored);
        Assert.True(restored.IsValid);
    }

    [Fact]
    public void ShipControlComponent_RejectsInvalidInputAxes()
    {
        var control = new ShipControlComponent();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            control.SetInput(new ShipControlState(1.1f, 0f, 0f, 0f)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            control.SetInput(new ShipControlState(float.NaN, 0f, 0f, 0f)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            control.SetInput(new ShipControlState(0f, 0f, 0f, 0f, Strafe: 1.1f)));
    }

    [Fact]
    public void ClientShipInput_ValidatesSequenceAndControlState()
    {
        var valid = new ClientShipInput(
            NetworkMessageTypes.ShipInput,
            1,
            new ShipControlState(1f, 0f, -1f, 0.5f));

        Assert.True(valid.IsValid);
        Assert.False((valid with { Sequence = 0 }).IsValid);
        Assert.False((valid with { Input = new ShipControlState(2f, 0f, 0f, 0f) }).IsValid);
        Assert.False((valid with { Type = NetworkMessageTypes.PlaceBlock }).IsValid);
    }

    [Fact]
    public void EntityTransformInterpolator_SmoothlyInterpolatesPositionAndRotation()
    {
        var initial = new EntityTransformState(
            42,
            "ship_scout",
            new Vector3State(0f, 0f, 0f),
            QuaternionState.From(Quaternion.Identity),
            new Vector3State(1f, 1f, 1f));
        var target = initial with
        {
            Position = new Vector3State(10f, 4f, -2f),
            Rotation = QuaternionState.From(Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI))
        };

        var interpolator = new EntityTransformInterpolator(initial, 1f);
        interpolator.Push(target);
        interpolator.Advance(0.5f);

        EntityTransformState halfway = interpolator.Current;
        Assert.Equal(5f, halfway.Position.X, 3);
        Assert.Equal(2f, halfway.Position.Y, 3);
        Assert.Equal(-1f, halfway.Position.Z, 3);
        Assert.Equal(1f, halfway.Rotation.ToQuaternion().Length(), 3);
    }

    [Fact]
    public void EntityTransformInterpolator_RejectsInvalidAndDifferentEntityStates()
    {
        var initial = new EntityTransformState(
            7,
            "ship_scout",
            new Vector3State(0f, 0f, 0f),
            QuaternionState.From(Quaternion.Identity),
            new Vector3State(1f, 1f, 1f));
        var interpolator = new EntityTransformInterpolator(initial);

        Assert.Throws<ArgumentException>(() => interpolator.Push(
            initial with { Position = new Vector3State(float.NaN, 0f, 0f) }));
        Assert.Throws<ArgumentException>(() => interpolator.Push(
            initial with { EntityId = 8 }));
        Assert.False((initial with { Rotation = new QuaternionState(0f, 0f, 0f, 0f) }).IsValid);
    }

    [Fact]
    public void EntityReplicationMessages_RoundTripThroughJson()
    {
        var state = new EntityTransformState(
            15,
            "ship_scout",
            new Vector3State(1.5f, 2f, -3f),
            QuaternionState.From(Quaternion.Identity),
            new Vector3State(1f, 1f, 1f));
        var message = new ServerMessage(
            NetworkMessageTypes.EntityDelta,
            EntityRevision: 12,
            Entities: [state],
            RemovedEntityIds: [9L, 10L]);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        string json = JsonSerializer.Serialize(message, options);
        ServerMessage restored = JsonSerializer.Deserialize<ServerMessage>(json, options)!;

        Assert.Equal(NetworkMessageTypes.EntityDelta, restored.Type);
        Assert.Equal(12L, restored.EntityRevision);
        Assert.Single(restored.Entities!);
        Assert.Equal(state, restored.Entities![0]);
        Assert.Equal(new long[] { 9L, 10L }, restored.RemovedEntityIds);
    }

    [Fact]
    public void EntitySnapshotMessage_RoundTripsControlledEntityId()
    {
        var state = new EntityTransformState(
            27,
            "ship_scout",
            new Vector3State(4f, 0f, 0f),
            QuaternionState.From(Quaternion.Identity),
            new Vector3State(1f, 1f, 1f));
        var message = new ServerMessage(
            NetworkMessageTypes.EntitySnapshot,
            EntityRevision: 3,
            Entities: [state],
            ControlledEntityId: 27);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        string json = JsonSerializer.Serialize(message, options);
        ServerMessage restored = JsonSerializer.Deserialize<ServerMessage>(json, options)!;

        Assert.Equal(NetworkMessageTypes.EntitySnapshot, restored.Type);
        Assert.Equal(27L, restored.ControlledEntityId);
        Assert.Contains(restored.Entities!, entity => entity.EntityId == restored.ControlledEntityId);
    }

    private sealed class MutatingEntitySystem(Action<EntityManager, Entity> action) : Engine.Entities.IEntitySystem
    {
        public void Update(EntityManager entities, float deltaSeconds)
        {
            foreach (Entity entity in entities.Query<TransformComponent, PhysicsComponent>())
                action(entities, entity);
        }
    }

    private sealed class MarkerComponent : IComponent { }
}
