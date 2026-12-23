using System.Numerics;
using Engine.Entities;
using Engine.Structures;
using Engine.World;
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
        Assert.Equal(2, collision.LastCollisionShapeCount);
        Assert.Equal(1, collision.LastBroadphasePairCount);
        Assert.Equal(1, collision.LastNarrowphaseTestCount);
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
    public void DynamicCollision_ResolvesTwoContactsInvolvingTheSameMiddleShip()
    {
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        Entity first = CreateShip(entities, content, new Vector3(-6.8f, 0f, 0f));
        Entity middle = CreateShip(entities, content, Vector3.Zero);
        Entity third = CreateShip(entities, content, new Vector3(6.8f, 0f, 0f));

        PhysicsComponent firstPhysics = first.GetComponent<PhysicsComponent>();
        PhysicsComponent middlePhysics = middle.GetComponent<PhysicsComponent>();
        PhysicsComponent thirdPhysics = third.GetComponent<PhysicsComponent>();
        float firstMass = first.GetComponent<ShipStructureComponent>().Structure.Stats.TotalMass;
        float middleMass = middle.GetComponent<ShipStructureComponent>().Structure.Stats.TotalMass;
        float thirdMass = third.GetComponent<ShipStructureComponent>().Structure.Stats.TotalMass;

        // Unequal incoming velocities avoid the physically symmetric case where
        // impulses from both sides cancel and the middle ship correctly stays still.
        firstPhysics.LinearVelocity = new Vector3(3f, 0f, 0f);
        middlePhysics.LinearVelocity = Vector3.Zero;
        thirdPhysics.LinearVelocity = new Vector3(-1f, 0f, 0f);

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
            + thirdPhysics.LinearVelocity * thirdMass;

        Assert.Equal(3, collision.LastBodyCount);
        Assert.Equal(2, collision.LastBroadphasePairCount);
        Assert.Equal(2, collision.LastResolvedContactCount);
        Assert.True(firstPhysics.LinearVelocity.X < 3f);
        Assert.True(middlePhysics.LinearVelocity.X > 0f);
        Assert.True(thirdPhysics.LinearVelocity.X > -3f);
        Assert.InRange(Vector3.Distance(initialMomentum, finalMomentum), 0f, 0.05f);
    }

    [Fact]
    public void DynamicCollision_FourShipContactIslandIsStableAcrossEntityCreationOrders()
    {
        FourShipSimulationResult forward = SimulateFourShipContactIsland(reverseCreationOrder: false);
        FourShipSimulationResult reverse = SimulateFourShipContactIsland(reverseCreationOrder: true);

        Assert.Equal(4, forward.BodyCount);
        Assert.Equal(3, forward.BroadphasePairCount);
        Assert.Equal(3, forward.ResolvedContactCount);
        Assert.Equal(forward.BodyCount, reverse.BodyCount);
        Assert.Equal(forward.BroadphasePairCount, reverse.BroadphasePairCount);
        Assert.Equal(forward.ResolvedContactCount, reverse.ResolvedContactCount);
        Assert.InRange(Vector3.Distance(forward.InitialMomentum, forward.FinalMomentum), 0f, 0.05f);
        Assert.InRange(Vector3.Distance(reverse.InitialMomentum, reverse.FinalMomentum), 0f, 0.05f);

        // Compare by physical position, not entity ID. Reversing spawn order must
        // not change the result of the same four-body contact island.
        for (int index = 0; index < forward.FinalVelocities.Length; index++)
        {
            Assert.InRange(
                Vector3.Distance(forward.FinalVelocities[index], reverse.FinalVelocities[index]),
                0f,
                1e-4f);
        }
    }

    private static FourShipSimulationResult SimulateFourShipContactIsland(bool reverseCreationOrder)
    {
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        Vector3[] positions =
        [
            new Vector3(-10.2f, 0f, 0f),
            new Vector3(-3.4f, 0f, 0f),
            new Vector3(3.4f, 0f, 0f),
            new Vector3(10.2f, 0f, 0f)
        ];
        Vector3[] velocities =
        [
            new Vector3(4f, 0f, 0f),
            new Vector3(1f, 0f, 0f),
            new Vector3(-1f, 0f, 0f),
            new Vector3(-2f, 0f, 0f)
        ];
        Entity[] ships = new Entity[positions.Length];

        IEnumerable<int> creationOrder = Enumerable.Range(0, positions.Length);
        if (reverseCreationOrder)
            creationOrder = creationOrder.Reverse();

        foreach (int index in creationOrder)
            ships[index] = CreateShip(entities, content, positions[index]);

        PhysicsComponent[] physics = ships
            .Select(ship => ship.GetComponent<PhysicsComponent>())
            .ToArray();
        float[] masses = ships
            .Select(ship => ship.GetComponent<ShipStructureComponent>().Structure.Stats.TotalMass)
            .ToArray();

        Vector3 initialMomentum = Vector3.Zero;
        for (int index = 0; index < physics.Length; index++)
        {
            physics[index].LinearVelocity = velocities[index];
            initialMomentum += velocities[index] * masses[index];
        }

        var collision = new DynamicShipCollisionSystem();
        var systems = new EntitySystemRunner();
        systems.Add(new KinematicMovementSystem());
        systems.Add(collision);
        systems.Update(entities, 1f / 60f);

        Vector3 finalMomentum = Vector3.Zero;
        for (int index = 0; index < physics.Length; index++)
            finalMomentum += physics[index].LinearVelocity * physics[index].Mass;

        return new FourShipSimulationResult(
            collision.LastBodyCount,
            collision.LastBroadphasePairCount,
            collision.LastResolvedContactCount,
            physics.Select(body => body.LinearVelocity).ToArray(),
            initialMomentum,
            finalMomentum);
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
        Entity first = CreateShip(entities, content, new Vector3(-2.5f, 0f, 0f));
        Entity second = CreateShip(entities, content, new Vector3(2.5f, 0f, 0f));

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
        Assert.Equal(0f, collision.LastNormalImpulse);
        Assert.Equal(-Vector3.UnitX, firstPhysics.LinearVelocity);
        Assert.Equal(Vector3.UnitX, secondPhysics.LinearVelocity);
    }

    [Fact]
    public void DynamicCollision_ResolvesContactBetweenMovingNonShipBodies()
    {
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        Entity first = entities.Spawn("asteroid_small");
        Entity second = entities.Spawn("asteroid_small");
        first.GetComponent<TransformComponent>().Position = new Vector3(-0.75f, 0f, 0f);
        second.GetComponent<TransformComponent>().Position = new Vector3(0.75f, 0f, 0f);

        PhysicsComponent firstPhysics = first.GetComponent<PhysicsComponent>();
        PhysicsComponent secondPhysics = second.GetComponent<PhysicsComponent>();
        firstPhysics.LinearVelocity = new Vector3(3f, 0f, 0f);
        secondPhysics.LinearVelocity = new Vector3(-3f, 0f, 0f);
        Vector3 initialMomentum =
            firstPhysics.LinearVelocity * firstPhysics.Mass
            + secondPhysics.LinearVelocity * secondPhysics.Mass;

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
        Assert.Equal(1, collision.LastResolvedContactCount);
        Assert.True(collision.LastNormalImpulse > 0f);
        Assert.True(firstPhysics.LinearVelocity.X < 3f);
        Assert.True(secondPhysics.LinearVelocity.X > -3f);
        Assert.InRange(Vector3.Distance(initialMomentum, finalMomentum), 0f, 0.02f);
    }

    [Fact]
    public void DynamicCollision_ResolvesShipAgainstMovingAsteroid()
    {
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        Entity ship = CreateShip(entities, content, Vector3.Zero);
        ShipStructureComponent shipStructure = ship.GetComponent<ShipStructureComponent>();
        BlockStructure structure = shipStructure.Structure;
        Assert.True(shipStructure.TryGetCollisionProxy(out BlockInstanceGeometry shipProxy));

        Entity asteroid = entities.Spawn("asteroid_small");
        DynamicColliderShape asteroidShape =
            asteroid.GetComponent<DynamicColliderComponent>().Colliders[0];
        Vector3 asteroidHalfSize = asteroidShape.Geometry.Dimensions.Value * 0.5f;
        Vector3 asteroidLocalCenter = asteroidShape.Geometry.Center;
        float shipRight = shipProxy.Center.X + shipProxy.Dimensions.Value.X * 0.5f;
        Vector3 shipPosition = ship.GetComponent<TransformComponent>().Position;
        asteroid.GetComponent<TransformComponent>().Position = new Vector3(
            shipPosition.X + shipRight - 0.1f - asteroidLocalCenter.X + asteroidHalfSize.X,
            shipPosition.Y + shipProxy.Center.Y - asteroidLocalCenter.Y,
            shipPosition.Z + shipProxy.Center.Z - asteroidLocalCenter.Z);

        PhysicsComponent shipPhysics = ship.GetComponent<PhysicsComponent>();
        PhysicsComponent asteroidPhysics = asteroid.GetComponent<PhysicsComponent>();
        shipPhysics.SetMass(structure.Stats.TotalMass);
        shipPhysics.LinearVelocity = Vector3.UnitX;
        asteroidPhysics.LinearVelocity = -Vector3.UnitX;

        Vector3 initialMomentum =
            shipPhysics.LinearVelocity * shipPhysics.Mass
            + asteroidPhysics.LinearVelocity * asteroidPhysics.Mass;

        var collision = new DynamicShipCollisionSystem();
        var systems = new EntitySystemRunner();
        systems.Add(new KinematicMovementSystem());
        systems.Add(collision);
        systems.Update(entities, 1f / 60f);

        Vector3 finalMomentum =
            shipPhysics.LinearVelocity * shipPhysics.Mass
            + asteroidPhysics.LinearVelocity * asteroidPhysics.Mass;

        Assert.Equal(2, collision.LastBodyCount);
        Assert.Equal(2, collision.LastCollisionShapeCount);
        Assert.Equal(1, collision.LastBroadphasePairCount);
        Assert.Equal(1, collision.LastResolvedContactCount);
        Assert.True(collision.LastNormalImpulse > 0f);
        Assert.True(shipPhysics.LinearVelocity.X < 1f);
        Assert.True(asteroidPhysics.LinearVelocity.X > -1f);
        Assert.InRange(Vector3.Distance(initialMomentum, finalMomentum), 0f, 0.05f);
    }

    [Fact]
    public void DynamicCollision_GenericBodyUsesContinuousCollisionDetection()
    {
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        Entity first = entities.Spawn("asteroid_small");
        Entity second = entities.Spawn("asteroid_small");
        first.GetComponent<TransformComponent>().Position = new Vector3(-10f, 0f, 0f);
        second.GetComponent<TransformComponent>().Position = new Vector3(10f, 0f, 0f);

        PhysicsComponent firstPhysics = first.GetComponent<PhysicsComponent>();
        PhysicsComponent secondPhysics = second.GetComponent<PhysicsComponent>();
        firstPhysics.LinearVelocity = new Vector3(1_000f, 0f, 0f);
        secondPhysics.LinearVelocity = new Vector3(-1_000f, 0f, 0f);
        Vector3 initialMomentum =
            firstPhysics.LinearVelocity * firstPhysics.Mass
            + secondPhysics.LinearVelocity * secondPhysics.Mass;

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
        Assert.InRange(Vector3.Distance(initialMomentum, finalMomentum), 0f, 0.2f);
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
    public void DynamicCollision_SparseBodySetUsesSweepAndPruneCandidateFiltering()
    {
        const int bodyCount = 96;
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();

        for (int index = 0; index < bodyCount; index++)
        {
            Entity asteroid = entities.Spawn("asteroid_small");
            asteroid.GetComponent<TransformComponent>().Position =
                new Vector3(index * 100f, 0f, 0f);
        }

        var collision = new DynamicShipCollisionSystem();
        collision.Update(entities, 1f / 60f);

        int allPossiblePairs = bodyCount * (bodyCount - 1) / 2;
        Assert.Equal(bodyCount, collision.LastBodyCount);
        Assert.Equal(0, collision.LastBroadphasePairCount);
        Assert.Equal(0, collision.LastNarrowphaseTestCount);
        Assert.True(
            collision.LastBroadphaseCandidateCheckCount < allPossiblePairs / 10,
            $"Sweep-and-prune checked {collision.LastBroadphaseCandidateCheckCount} candidates; " +
            $"an all-pairs pass would check {allPossiblePairs} pairs.");
    }

    [Fact]
    public void DynamicCollision_ReusesSparseBroadphaseBuffersAfterWarmup()
    {
        const int bodyCount = 96;
        const int warmupTicks = 32;
        const int measuredTicks = 128;
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();

        for (int index = 0; index < bodyCount; index++)
        {
            Entity asteroid = entities.Spawn("asteroid_small");
            asteroid.GetComponent<TransformComponent>().Position =
                new Vector3(index * 100f, 0f, 0f);
        }

        var collision = new DynamicShipCollisionSystem();
        for (int tick = 0; tick < warmupTicks; tick++)
            collision.Update(entities, 1f / 60f);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int tick = 0; tick < measuredTicks; tick++)
            collision.Update(entities, 1f / 60f);
        long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        Assert.Equal(bodyCount, collision.LastBodyCount);
        Assert.Equal(0, collision.LastBroadphasePairCount);
        Assert.True(
            allocatedBytes <= 64,
            $"Sparse collision simulation allocated {allocatedBytes} managed bytes across " +
            $"{measuredTicks} warmed-up ticks; expected no per-tick workspace allocations.");
    }

    [Fact]
    public void DynamicCollision_ReusesWorkspaceDuringPersistentShipContact()
    {
        const int warmupTicks = 32;
        const int measuredTicks = 128;
        const float deltaSeconds = 1f / 60f;
        Vector3 firstPosition = new(-3.2f, 0f, 0f);
        Vector3 secondPosition = new(3.2f, 0f, 0f);

        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        Entity first = CreateShip(entities, content, firstPosition);
        Entity second = CreateShip(entities, content, secondPosition);
        TransformComponent firstTransform = first.GetComponent<TransformComponent>();
        TransformComponent secondTransform = second.GetComponent<TransformComponent>();
        var collision = new DynamicShipCollisionSystem();

        for (int tick = 0; tick < warmupTicks; tick++)
        {
            firstTransform.Position = firstPosition;
            secondTransform.Position = secondPosition;
            collision.Update(entities, deltaSeconds);
        }

        Assert.Equal(1, collision.LastResolvedContactCount);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        bool everyTickResolvedContact = true;
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int tick = 0; tick < measuredTicks; tick++)
        {
            firstTransform.Position = firstPosition;
            secondTransform.Position = secondPosition;
            collision.Update(entities, deltaSeconds);
            everyTickResolvedContact &= collision.LastResolvedContactCount == 1;
        }
        long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        Assert.True(everyTickResolvedContact,
            "The repeated-contact scenario stopped producing a resolved ship manifold.");
        Assert.True(
            allocatedBytes <= 64,
            $"Persistent ship contact allocated {allocatedBytes} managed bytes across " +
            $"{measuredTicks} warmed-up ticks; expected no per-tick workspace allocations.");
    }

    private readonly record struct FourShipSimulationResult(
        int BodyCount,
        int BroadphasePairCount,
        int ResolvedContactCount,
        Vector3[] FinalVelocities,
        Vector3 InitialMomentum,
        Vector3 FinalMomentum);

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
