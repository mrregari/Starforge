using System.Numerics;
using Engine.Entities;
using Engine.Prototypes;
using GameShared.Components;
using GameShared.Content;
using GameShared.Systems;
using Xunit;

namespace Starforge.Tests;

public sealed class EntityRuntimeTests
{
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
