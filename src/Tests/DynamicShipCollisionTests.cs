using System.Numerics;
using Engine.Entities;
using Engine.Structures;
using GameShared.Components;
using GameShared.Content;
using GameShared.Physics;
using GameShared.Systems;
using Xunit;

namespace Starforge.Tests;

public sealed class DynamicShipCollisionTests
{
    [Fact]
    public void DynamicCollision_TransfersMomentumBetweenApproachingShips()
    {
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        Entity first = CreateShip(entities, content, new Vector3(-3.4f, 0f, 0f));
        Entity second = CreateShip(entities, content, new Vector3(3.4f, 0f, 0f));

        PhysicsComponent firstPhysics = first.GetComponent<PhysicsComponent>();
        PhysicsComponent secondPhysics = second.GetComponent<PhysicsComponent>();
        float firstMass = first.GetComponent<ShipStructureComponent>().Structure.Stats.TotalMass;
        float secondMass = second.GetComponent<ShipStructureComponent>().Structure.Stats.TotalMass;
        firstPhysics.LinearVelocity = new Vector3(3f, 0f, 0f);
        secondPhysics.LinearVelocity = new Vector3(-3f, 0f, 0f);

        Vector3 initialMomentum =
            firstPhysics.LinearVelocity * firstMass
            + secondPhysics.LinearVelocity * secondMass;

        var collision = new DynamicShipCollisionSystem();
        var systems = new EntitySystemRunner();
        systems.Add(new KinematicMovementSystem());
        systems.Add(collision);

        systems.Update(entities, 1f / 60f);

        Vector3 finalMomentum =
            firstPhysics.LinearVelocity * firstPhysics.Mass
            + secondPhysics.LinearVelocity * secondPhysics.Mass;

        Assert.Equal(2, collision.LastBodyCount);
        Assert.Equal(1, collision.LastBroadphasePairCount);
        Assert.True(collision.LastNarrowphaseTestCount > 0);
        Assert.Equal(1, collision.LastResolvedContactCount);
        Assert.True(
            collision.LastResolvedManifoldPointCount >= 2,
            $"Expected a multi-point face manifold, got {collision.LastResolvedManifoldPointCount} point(s).");
        Assert.True(
            collision.LastNormalImpulse > 0f,
            $"No normal impulse: normal={collision.LastContactNormal}, " +
            $"firstVelocity={firstPhysics.LinearVelocity}, secondVelocity={secondPhysics.LinearVelocity}, " +
            $"point={collision.LastContactPoint}, penetration={collision.LastPenetration}.");
        Assert.True(firstPhysics.LinearVelocity.X < 3f);
        Assert.True(secondPhysics.LinearVelocity.X > -3f);
        Assert.InRange(Vector3.Distance(initialMomentum, finalMomentum), 0f, 0.02f);

        TransformComponent firstTransform = first.GetComponent<TransformComponent>();
        TransformComponent secondTransform = second.GetComponent<TransformComponent>();
        Assert.True(firstTransform.Position.X < -3.4f);
        Assert.True(secondTransform.Position.X > 3.4f);
    }

    [Fact]
    public void DynamicCollision_TranslationalCcdStopsShipsThatCrossWithinOneTick()
    {
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        Entity first = CreateShip(entities, content, new Vector3(-10f, 0f, 0f));
        Entity second = CreateShip(entities, content, new Vector3(10f, 0f, 0f));

        PhysicsComponent firstPhysics = first.GetComponent<PhysicsComponent>();
        PhysicsComponent secondPhysics = second.GetComponent<PhysicsComponent>();
        float firstMass = first.GetComponent<ShipStructureComponent>().Structure.Stats.TotalMass;
        float secondMass = second.GetComponent<ShipStructureComponent>().Structure.Stats.TotalMass;
        firstPhysics.LinearVelocity = new Vector3(1_000f, 0f, 0f);
        secondPhysics.LinearVelocity = new Vector3(-1_000f, 0f, 0f);

        Vector3 initialMomentum =
            firstPhysics.LinearVelocity * firstMass
            + secondPhysics.LinearVelocity * secondMass;

        var stepContext = new PhysicsStepContext();
        var collision = new DynamicShipCollisionSystem(stepContext);
        var systems = new EntitySystemRunner();
        systems.Add(new KinematicMovementSystem(stepContext));
        systems.Add(collision);

        systems.Update(entities, 0.02f);

        Vector3 finalMomentum =
            firstPhysics.LinearVelocity * firstPhysics.Mass
            + secondPhysics.LinearVelocity * secondPhysics.Mass;

        Assert.Equal(2, collision.LastBodyCount);
        Assert.Equal(1, collision.LastBroadphasePairCount);
        Assert.Equal(1, collision.LastResolvedContactCount);
        Assert.Equal(1, collision.LastSweptContactCount);
        Assert.True(collision.LastNormalImpulse > 0f);
        Assert.True(firstPhysics.LinearVelocity.X < 1_000f);
        Assert.True(secondPhysics.LinearVelocity.X > -1_000f);
        Assert.InRange(Vector3.Distance(initialMomentum, finalMomentum), 0f, 0.2f);
    }

    [Fact]
    public void DynamicCollision_SeparatingOverlapDoesNotApplyAnImpulse()
    {
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        // Один блок ядра исключает перекрёстное зацепление крыльев стартовых кораблей.
        Entity first = CreateCoreShip(entities, content, new Vector3(-0.4f, 0f, 0f));
        Entity second = CreateCoreShip(entities, content, new Vector3(0.4f, 0f, 0f));

        PhysicsComponent firstPhysics = first.GetComponent<PhysicsComponent>();
        PhysicsComponent secondPhysics = second.GetComponent<PhysicsComponent>();
        firstPhysics.LinearVelocity = -Vector3.UnitX;
        secondPhysics.LinearVelocity = Vector3.UnitX;

        var collision = new DynamicShipCollisionSystem();
        var systems = new EntitySystemRunner();
        systems.Add(new KinematicMovementSystem());
        systems.Add(collision);

        systems.Update(entities, 1f / 60f);

        Assert.Equal(1, collision.LastResolvedContactCount);
        Assert.Equal(1, collision.LastResolvedManifoldCount);
        Assert.Equal(0f, collision.LastNormalImpulse);
        Assert.Equal(-Vector3.UnitX, firstPhysics.LinearVelocity);
        Assert.Equal(Vector3.UnitX, secondPhysics.LinearVelocity);
    }

    [Fact]
    public void DynamicCollision_SeparatedShipsSkipNarrowphase()
    {
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        CreateShip(entities, content, new Vector3(-20f, 0f, 0f));
        CreateShip(entities, content, new Vector3(20f, 0f, 0f));

        var collision = new DynamicShipCollisionSystem();
        collision.Update(entities, 1f / 60f);

        Assert.Equal(2, collision.LastBodyCount);
        Assert.Equal(0, collision.LastBroadphasePairCount);
        Assert.Equal(0, collision.LastNarrowphaseTestCount);
        Assert.Equal(0, collision.LastResolvedContactCount);
    }

    [Fact]
    public void DynamicCollision_ResolvesThreeShipContactChainInOneStep()
    {
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        Entity first = CreateShip(entities, content, new Vector3(-6.8f, 0f, 0f));
        Entity middle = CreateShip(entities, content, Vector3.Zero);
        Entity third = CreateShip(entities, content, new Vector3(6.8f, 0f, 0f));

        PhysicsComponent firstPhysics = first.GetComponent<PhysicsComponent>();
        PhysicsComponent middlePhysics = middle.GetComponent<PhysicsComponent>();
        PhysicsComponent thirdPhysics = third.GetComponent<PhysicsComponent>();
        firstPhysics.LinearVelocity = new Vector3(3f, 0f, 0f);
        thirdPhysics.LinearVelocity = new Vector3(-3f, 0f, 0f);

        float firstMass = first.GetComponent<ShipStructureComponent>().Structure.Stats.TotalMass;
        float middleMass = middle.GetComponent<ShipStructureComponent>().Structure.Stats.TotalMass;
        float thirdMass = third.GetComponent<ShipStructureComponent>().Structure.Stats.TotalMass;
        Vector3 initialMomentum =
            firstPhysics.LinearVelocity * firstMass
            + middlePhysics.LinearVelocity * middleMass
            + thirdPhysics.LinearVelocity * thirdMass;

        var collision = new DynamicShipCollisionSystem();
        var systems = new EntitySystemRunner();
        systems.Add(new KinematicMovementSystem());
        systems.Add(collision);

        systems.Update(entities, 1f / 60f);

        Vector3 finalMomentum =
            firstPhysics.LinearVelocity * firstPhysics.Mass
            + middlePhysics.LinearVelocity * middlePhysics.Mass
            + thirdPhysics.LinearVelocity * thirdPhysics.Mass;

        Assert.Equal(3, collision.LastBodyCount);
        Assert.Equal(2, collision.LastBroadphasePairCount);
        Assert.Equal(2, collision.LastResolvedContactCount);
        Assert.All(
            new[] { firstPhysics, middlePhysics, thirdPhysics },
            physics =>
            {
                Assert.True(float.IsFinite(physics.LinearVelocity.X));
                Assert.True(float.IsFinite(physics.LinearVelocity.Y));
                Assert.True(float.IsFinite(physics.LinearVelocity.Z));
            });
        Assert.InRange(Vector3.Distance(initialMomentum, finalMomentum), 0f, 0.03f);
        Assert.True(firstPhysics.LinearVelocity.X < 3f);
        Assert.True(thirdPhysics.LinearVelocity.X > -3f);
    }

    private static Entity CreateCoreShip(
        EntityManager entities,
        GameContent content,
        Vector3 position)
    {
        Entity ship = entities.Spawn("ship_scout");
        var structure = new BlockStructure("Collision test ship", 3, 3, 3, content.Blocks);
        ship.SetComponent(new ShipStructureComponent(structure));
        ship.GetComponent<TransformComponent>().Position = position;
        return ship;
    }

    private static Entity CreateShip(
        EntityManager entities,
        GameContent content,
        Vector3 position)
    {
        Entity ship = entities.Spawn("ship_scout");
        ship.SetComponent(new ShipStructureComponent(StarterShipFactory.Create(content.Blocks)));
        ship.GetComponent<TransformComponent>().Position = position;
        return ship;
    }
}
