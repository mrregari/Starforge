using System.Numerics;
using Engine.Entities;
using Engine.Structures;
using Engine.World;
using GameShared.Components;
using GameShared.Content;
using GameShared.Debugging;
using GameShared.Physics;
using GameShared.Systems;
using GameShared.World;
using Starforge.Server.World;
using Xunit;

namespace Starforge.Tests;

[Collection("ServerIntegration")]
public sealed class StaticArenaCollisionTests
{
    [Fact]
    public void SweptSat_PreventsFastShipFromPassingThroughThinPanel()
    {
        var ship = new OrientedBox3(
            Vector3.Zero,
            new Vector3(1f, 1f, 1f),
            Quaternion.Identity);
        var thinPanel = new OrientedBox3(
            new Vector3(5f, 0f, 0f),
            new Vector3(0.125f, 5f, 5f),
            Quaternion.Identity);

        bool hit = StaticBoxCollisionSolver.TrySweep(
            ship, new Vector3(100f, 0f, 0f), thinPanel,
            out float timeOfImpact, out Vector3 normal);

        Assert.True(hit);
        Assert.InRange(timeOfImpact, 0.038f, 0.040f);
        Assert.Equal(-Vector3.UnitX, normal);
    }

    [Fact]
    public void StaticBoxRaycast_ReturnsNearestObstacleAndHonorsEnabledState()
    {
        var geometry = new[]
        {
            new DebugArenaPrimitive(
                "far", new Vector3(10f, 0f, 0f), new Vector3(2f),
                Quaternion.Identity, Vector4.One, true),
            new DebugArenaPrimitive(
                "near", new Vector3(5f, 0f, 0f), new Vector3(2f),
                Quaternion.Identity, Vector4.One, true)
        };
        var system = new StaticBoxCollisionSystem(geometry);

        Assert.True(system.TryRaycast(
            Vector3.Zero, Vector3.UnitX, 20f, out float hitDistance));
        Assert.Equal(4f, hitDistance, 4);

        system.Enabled = false;
        Assert.False(system.TryRaycast(
            Vector3.Zero, Vector3.UnitX, 20f, out _));
        Assert.False(system.TryRaycast(
            Vector3.Zero, Vector3.Zero, 20f, out _));
    }

    [Fact]
    public void StaticBoxRaycast_UsesOrientedColliderAxes()
    {
        var geometry = new[]
        {
            new DebugArenaPrimitive(
                "rotated", new Vector3(0f, 0f, 5f), new Vector3(4f, 2f, 1f),
                Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f),
                Vector4.One, true)
        };
        var system = new StaticBoxCollisionSystem(geometry);

        Assert.True(system.TryRaycast(
            Vector3.Zero, Vector3.UnitZ, 10f, out float hitDistance));
        Assert.Equal(3f, hitDistance, 4);
    }

    [Fact]
    public void OverlapSat_ReturnsMinimumTranslationDirectionAndDepth()
    {
        var first = new OrientedBox3(
            new Vector3(1.5f, 0f, 0f),
            Vector3.One,
            Quaternion.Identity);
        var second = new OrientedBox3(
            Vector3.Zero,
            Vector3.One,
            Quaternion.Identity);

        bool overlap = StaticBoxCollisionSolver.TryGetOverlap(
            first, second, out Vector3 normal, out float penetration);

        Assert.True(overlap);
        Assert.Equal(Vector3.UnitX, normal);
        Assert.Equal(0.5f, penetration, 4);
    }

    [Fact]
    public void ConvexBlockOverlap_RejectsEmptyCornerInsideWedgeBounds()
    {
        ConvexBlockShape wedge = ConvexBlockShapeLibrary.Get(BlockShapeKind.Wedge);
        ConvexBlockShape box = ConvexBlockShapeLibrary.Get(BlockShapeKind.Box);
        var wedgeGeometry = new BlockInstanceGeometry(
            Vector3.Zero,
            new BlockDimensions(new Vector3(2f, 2f, 2f)),
            Quaternion.Identity);
        var obstacleGeometry = new BlockInstanceGeometry(
            new Vector3(0.25f, 0.25f, 0f),
            new BlockDimensions(new Vector3(0.1f, 0.1f, 0.1f)),
            Quaternion.Identity);

        // AABB/OBB envelope overlaps, but the obstacle is in the missing upper-right wedge corner.
        Assert.True(wedgeGeometry.Overlaps(obstacleGeometry));
        Assert.False(ConvexBlockCollision.TryGetOverlap(
            wedge, wedgeGeometry, box, obstacleGeometry,
            out _, out _));
    }

    [Fact]
    public void ConvexBlockSweep_RejectsEmptyCornerButDetectsRealWedgeImpact()
    {
        ConvexBlockShape wedge = ConvexBlockShapeLibrary.Get(BlockShapeKind.Wedge);
        ConvexBlockShape box = ConvexBlockShapeLibrary.Get(BlockShapeKind.Box);
        var movingGeometry = new BlockInstanceGeometry(
            Vector3.Zero,
            new BlockDimensions(new Vector3(2f, 2f, 2f)),
            Quaternion.Identity);
        var emptyCornerObstacle = new BlockInstanceGeometry(
            new Vector3(0.25f, 0.25f, 0f),
            new BlockDimensions(new Vector3(0.1f, 0.1f, 0.1f)),
            Quaternion.Identity);

        Assert.False(ConvexBlockCollision.TrySweep(
            wedge, movingGeometry, new Vector3(0.3f, 0f, 0f),
            box, emptyCornerObstacle, out _, out _));

        var incomingWedge = new BlockInstanceGeometry(
            new Vector3(-3f, 0f, 0f),
            new BlockDimensions(new Vector3(2f, 2f, 2f)),
            Quaternion.Identity);
        var solidObstacle = new BlockInstanceGeometry(
            new Vector3(-1f, -0.5f, 0f),
            new BlockDimensions(new Vector3(0.2f, 0.2f, 0.2f)),
            Quaternion.Identity);

        Assert.True(ConvexBlockCollision.TrySweep(
            wedge, incomingWedge, new Vector3(2.2f, 0f, 0f),
            box, solidObstacle, out float timeOfImpact, out Vector3 normal));
        Assert.InRange(timeOfImpact, 0.5f, 0.8f);
        Assert.True(Vector3.Dot(normal, Vector3.UnitX) < 0f);
    }



    [Fact]
    public void ShipControl_OffCenterEngineStillMovesForwardWithRotationalCollisionEnabled()
    {
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        Entity ship = entities.Spawn("ship_scout");

        var structure = new BlockStructure("Server propulsion CCD test", 9, 9, 9, content.Blocks);
        int cx = structure.Core.X;
        int cy = structure.Core.Y;
        int cz = structure.Core.Z;
        Assert.True(structure.PlaceBlockAt(cx + 1, cy, cz, "block_hull"));
        Assert.True(structure.PlaceBlockAt(cx - 1, cy, cz, "block_engine"));
        Assert.True(structure.PlaceBlockAt(cx, cy + 1, cz, "block_reactor"));

        Quaternion sideRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.PI / 2f);
        Quaternion liftRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2f);
        var sideThruster = new SpatialBlockPlacement(
            content.Blocks.Get("block_engine").Id,
            new BlockInstanceGeometry(
                structure.CellToLocal(cx, cy, cz + 1),
                BlockDimensions.Unit,
                sideRotation));
        var liftThruster = new SpatialBlockPlacement(
            content.Blocks.Get("block_engine").Id,
            new BlockInstanceGeometry(
                structure.CellToLocal(cx, cy - 1, cz),
                BlockDimensions.Unit,
                liftRotation));
        Assert.True(structure.TryPlaceSpatialBlocks([sideThruster, liftThruster], out _));
        ship.SetComponent(new ShipStructureComponent(structure));

        TransformComponent transform = ship.GetComponent<TransformComponent>();
        PhysicsComponent physics = ship.GetComponent<PhysicsComponent>();
        ShipControlComponent control = ship.GetComponent<ShipControlComponent>();
        // Keep the entire test ship above the home arena floor; this test targets
        // thrust/rotational CCD rather than initial depenetration of an embedded hull.
        transform.Position = new Vector3(0f, 2f, 0f);
        control.SetInput(new ShipControlState(
            Throttle: 1f, Pitch: 0f, Yaw: 0f, Roll: 0f));

        var systems = new EntitySystemRunner();
        systems.Add(new ShipControlSystem());
        systems.Add(new KinematicMovementSystem());
        systems.Add(new StaticBoxCollisionSystem());

        for (int tick = 0; tick < 120; tick++)
            systems.Update(entities, 1f / 60f);

        Assert.True(
            transform.Position.Z < -0.001f,
            $"Forward thrust was blocked by static/rotational collision: position={transform.Position}, " +
            $"linear={physics.LinearVelocity}, angular={physics.AngularVelocity}.");
    }

    [Fact]
    public void StarterShip_FliesForwardWithHomeArenaCollisionEnabled()
    {
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        Entity ship = entities.Spawn("ship_scout");
        var structure = StarterShipFactory.Create(content.Blocks);
        ship.SetComponent(new ShipStructureComponent(structure));

        TransformComponent transform = ship.GetComponent<TransformComponent>();
        PhysicsComponent physics = ship.GetComponent<PhysicsComponent>();
        ShipControlComponent control = ship.GetComponent<ShipControlComponent>();
        transform.Position = new Vector3(0f, 2f, 0f);
        control.SetInput(new ShipControlState(
            Throttle: 1f, Pitch: 0f, Yaw: 0f, Roll: 0f));

        var systems = new EntitySystemRunner();
        systems.Add(new ShipControlSystem());
        systems.Add(new KinematicMovementSystem());
        systems.Add(new StaticBoxCollisionSystem());

        for (int tick = 0; tick < 120; tick++)
            systems.Update(entities, 1f / 60f);

        Assert.True(
            physics.LinearVelocity.Z < -1f,
            $"Starter engines produced no forward velocity: linear={physics.LinearVelocity}, " +
            $"actuators={structure.SpatialBlockCount}, propulsion={ship.GetComponent<ShipStructureComponent>().GetPropulsionStats()}.");
        Assert.True(
            transform.Position.Z < -1f,
            $"Starter ship did not move through the home arena: position={transform.Position}, " +
            $"linear={physics.LinearVelocity}, angular={physics.AngularVelocity}.");
    }

    [Fact]
    public void RotationalSweep_DetectsMidArcHitWhenBothEndpointPosesAreClear()
    {
        ConvexBlockShape box = ConvexBlockShapeLibrary.Get(BlockShapeKind.Box);
        var rotatingBar = new BlockInstanceGeometry(
            Vector3.Zero,
            new BlockDimensions(new Vector3(4f, 0.2f, 0.2f)),
            Quaternion.Identity);
        var obstacle = new BlockInstanceGeometry(
            new Vector3(1.3f, 1.3f, 0f),
            new BlockDimensions(new Vector3(0.2f)),
            Quaternion.Identity);
        Quaternion endRotation = Quaternion.CreateFromAxisAngle(
            Vector3.UnitZ, MathF.PI * 0.5f);
        var endPose = new BlockInstanceGeometry(
            Vector3.Zero, rotatingBar.Dimensions, endRotation);

        Assert.False(ConvexBlockCollision.TryGetOverlap(
            box, rotatingBar, box, obstacle, out _, out _));
        Assert.False(ConvexBlockCollision.TryGetOverlap(
            box, endPose, box, obstacle, out _, out _));

        bool hit = ConvexBlockCollision.TrySweepRotational(
            box,
            rotatingBar,
            Vector3.Zero,
            Vector3.Zero,
            Vector3.UnitZ * (MathF.PI * 0.5f),
            box,
            obstacle,
            out float timeOfImpact,
            out Vector3 normal);

        Assert.True(hit);
        Assert.InRange(timeOfImpact, 0.2f, 0.8f);
        Assert.True(normal.LengthSquared() > 0.9f);
    }



    [Fact]
    public void RotationalPairSweep_DetectsMidArcContactWhenBothBodiesRotate()
    {
        ConvexBlockShape box = ConvexBlockShapeLibrary.Get(BlockShapeKind.Box);
        var rotatingBar = new BlockInstanceGeometry(
            Vector3.Zero,
            new BlockDimensions(new Vector3(4f, 0.2f, 0.2f)),
            Quaternion.Identity);
        var rotatingObstacle = new BlockInstanceGeometry(
            new Vector3(1.3f, 1.3f, 0f),
            new BlockDimensions(new Vector3(0.35f, 0.18f, 0.25f)),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.15f));
        Quaternion barEndRotation = Quaternion.CreateFromAxisAngle(
            Vector3.UnitZ, MathF.PI * 0.5f);
        Quaternion obstacleEndRotation = Quaternion.CreateFromAxisAngle(
            Vector3.UnitZ, 0.2f);

        var barEnd = new BlockInstanceGeometry(
            Vector3.Zero, rotatingBar.Dimensions, barEndRotation);
        var obstacleEnd = new BlockInstanceGeometry(
            rotatingObstacle.Center, rotatingObstacle.Dimensions, obstacleEndRotation);

        Assert.False(ConvexBlockCollision.TryGetOverlap(
            box, rotatingBar, box, rotatingObstacle, out _, out _));
        Assert.False(ConvexBlockCollision.TryGetOverlap(
            box, barEnd, box, obstacleEnd, out _, out _));

        bool hit = ConvexBlockCollision.TrySweepRotationalPair(
            box,
            rotatingBar,
            Vector3.Zero,
            Vector3.Zero,
            Vector3.UnitZ * (MathF.PI * 0.5f),
            box,
            rotatingObstacle,
            rotatingObstacle.Center,
            Vector3.Zero,
            Vector3.UnitZ * 0.35f,
            out float timeOfImpact,
            out Vector3 normal,
            out BlockInstanceGeometry impactBar,
            out BlockInstanceGeometry impactObstacle);

        Assert.True(hit);
        Assert.InRange(timeOfImpact, 0.2f, 0.8f);
        Assert.True(normal.LengthSquared() > 0.9f);
        Assert.True(impactBar.IsValid);
        Assert.True(impactObstacle.IsValid);
    }

    [Fact]
    public void RotationalSweep_DoesNotBlockMotionParallelToSeparatingPlane()
    {
        ConvexBlockShape box = ConvexBlockShapeLibrary.Get(BlockShapeKind.Box);
        var movingBar = new BlockInstanceGeometry(
            new Vector3(0f, 0.2f, 0f),
            new BlockDimensions(new Vector3(4f, 0.1f, 0.2f)),
            Quaternion.Identity);
        var floor = new BlockInstanceGeometry(
            new Vector3(0f, -0.5f, 0f),
            new BlockDimensions(new Vector3(20f, 1f, 20f)),
            Quaternion.Identity);

        bool hit = ConvexBlockCollision.TrySweepRotational(
            box,
            movingBar,
            new Vector3(0f, 0.2f, 0f),
            new Vector3(0f, 0f, -1f),
            Vector3.UnitY * 1.2f,
            box,
            floor,
            out _,
            out _);

        Assert.False(hit);
    }

    [Fact]
    public void RotationalSweep_UsesLinearPathWhenOmittedArcIsBelowCollisionSkin()
    {
        ConvexBlockShape box = ConvexBlockShapeLibrary.Get(BlockShapeKind.Box);
        var movingBox = new BlockInstanceGeometry(
            Vector3.Zero,
            new BlockDimensions(new Vector3(1f, 0.01f, 0.01f)),
            Quaternion.Identity);
        var obstacle = new BlockInstanceGeometry(
            new Vector3(0.5f, 0.0102f, 0f),
            new BlockDimensions(new Vector3(0.01f)),
            Quaternion.Identity);

        Assert.False(ConvexBlockCollision.TryGetOverlap(
            box, movingBox, box, obstacle, out _, out _));

        bool hit = ConvexBlockCollision.TrySweepRotational(
            box,
            movingBox,
            Vector3.Zero,
            Vector3.Zero,
            Vector3.UnitZ * 0.0005f,
            box,
            obstacle,
            out _,
            out _);

        Assert.False(hit);
    }

    [Fact]
    public void RotationalSweep_DoesNotHitWhenTouchingBodyMovesAway()
    {
        ConvexBlockShape box = ConvexBlockShapeLibrary.Get(BlockShapeKind.Box);
        var movingBox = new BlockInstanceGeometry(
            Vector3.Zero, BlockDimensions.Unit, Quaternion.Identity);
        var touchingObstacle = new BlockInstanceGeometry(
            Vector3.UnitX, BlockDimensions.Unit, Quaternion.Identity);

        bool hit = ConvexBlockCollision.TrySweepRotational(
            box,
            movingBox,
            Vector3.Zero,
            -Vector3.UnitX,
            Vector3.UnitZ * 0.2f,
            box,
            touchingObstacle,
            out _,
            out _);

        Assert.False(hit);
    }

    [Fact]
    public void RotationalSweep_RejectsObstacleOutsideTheAngularPath()
    {
        ConvexBlockShape box = ConvexBlockShapeLibrary.Get(BlockShapeKind.Box);
        var rotatingBar = new BlockInstanceGeometry(
            Vector3.Zero,
            new BlockDimensions(new Vector3(4f, 0.2f, 0.2f)),
            Quaternion.Identity);
        var obstacle = new BlockInstanceGeometry(
            new Vector3(-1.3f, 1.3f, 0f),
            new BlockDimensions(new Vector3(0.2f)),
            Quaternion.Identity);

        bool hit = ConvexBlockCollision.TrySweepRotational(
            box,
            rotatingBar,
            Vector3.Zero,
            Vector3.Zero,
            Vector3.UnitZ * (MathF.PI * 0.5f),
            box,
            obstacle,
            out _,
            out _);

        Assert.False(hit);
    }

    [Fact]
    public void SweptSat_DoesNotReportContactWhenShipMovesAwayFromTouchingWall()
    {
        var ship = new OrientedBox3(Vector3.Zero, Vector3.One, Quaternion.Identity);
        var wall = new OrientedBox3(
            new Vector3(2f, 0f, 0f),
            Vector3.One,
            Quaternion.Identity);

        bool hit = StaticBoxCollisionSolver.TrySweep(
            ship, new Vector3(-5f, 0f, 0f), wall,
            out _, out _);

        Assert.False(hit);
    }

    [Fact]
    public void HomeSector_ArenaCollisionCanBeDisabledAndRestoredWithoutRemovingSystem()
    {
        GameContent content = ContentLoader.Load();
        var runtimes = new SectorRuntimeManager(
            GalaxyRegistry.CreateDevelopmentRegistry(), content);
        SectorRuntime home = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);

        Assert.True(home.DebugArenaCollisionEnabled);
        Assert.True(home.SetDebugArenaCollisionEnabled(false));
        Assert.False(home.DebugArenaCollisionEnabled);
        Assert.True(home.SetDebugArenaCollisionEnabled(true));
        Assert.True(home.DebugArenaCollisionEnabled);

        SectorRuntime other = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
        Assert.False(other.SetDebugArenaCollisionEnabled(false));
        Assert.False(other.DebugArenaCollisionEnabled);
    }

    [Fact]
    public void HomeSector_RegistersArenaCollisionButOtherSectorsRemainUnchanged()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);

        SectorRuntime home = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
        SectorRuntime destination = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);

        Assert.Equal(4, home.Systems.Count);
        Assert.Equal(3, destination.Systems.Count);
        Assert.Equal(DebugArenaGeometry.ObstacleCount, new StaticBoxCollisionSystem().ColliderCount);
    }


    [Fact]
    public void AuthoritativeSimulation_SweepsRotatingShipThroughStaticObstacle()
    {
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        Entity ship = entities.Spawn("ship_scout");

        var structure = new BlockStructure("Rotational CCD test", 9, 9, 9, content.Blocks);
        ushort hullId = content.Blocks.Get("block_hull").Id;
        var leftPanel = new SpatialBlockPlacement(
            hullId,
            new BlockInstanceGeometry(
                new Vector3(-1.5f, 0f, 0f),
                new BlockDimensions(new Vector3(2f, 0.2f, 0.2f)),
                Quaternion.Identity));
        var rightPanel = new SpatialBlockPlacement(
            hullId,
            new BlockInstanceGeometry(
                new Vector3(1.5f, 0f, 0f),
                new BlockDimensions(new Vector3(2f, 0.2f, 0.2f)),
                Quaternion.Identity));
        Assert.True(
            structure.TryPlaceSpatialBlocks([leftPanel, rightPanel], out _),
            "The test ship must have a connected, symmetric long hull.");
        ship.SetComponent(new ShipStructureComponent(structure));

        var obstacle = new DebugArenaPrimitive(
            "rotational_ccd_obstacle",
            new Vector3(1.75f, 1.75f, 0f),
            new Vector3(0.2f),
            Quaternion.Identity,
            new Vector4(0.9f, 0.2f, 0.2f, 1f),
            IsObstacle: true);
        var collisionSystem = new StaticBoxCollisionSystem([obstacle]);
        var systems = new EntitySystemRunner();
        systems.Add(new KinematicMovementSystem());
        systems.Add(collisionSystem);

        PhysicsComponent physics = ship.GetComponent<PhysicsComponent>();
        physics.LinearVelocity = Vector3.Zero;
        physics.AngularVelocity = Vector3.UnitZ * (MathF.PI * 0.5f);

        systems.Update(entities, 1f);

        float postImpactNormalSpeed = Vector3.Dot(
            collisionSystem.LastImpactContactVelocity,
            collisionSystem.LastImpactContactNormal);
        Assert.True(
            postImpactNormalSpeed >= -1e-3f,
            $"Rotational contact must not retain inward velocity: speed={postImpactNormalSpeed}, " +
            $"normal={collisionSystem.LastImpactContactNormal}, velocity={collisionSystem.LastImpactContactVelocity}.");
        Assert.True(
            collisionSystem.LastImpactClosingSpeed > 0f,
            $"Rotation should create a closing contact; point={collisionSystem.LastImpactContactPoint}, " +
            $"normal={collisionSystem.LastImpactContactNormal}, velocity={collisionSystem.LastImpactContactVelocity}.");
        Assert.True(collisionSystem.LastImpactContactPoint.LengthSquared() > 0.1f);
        Assert.True(collisionSystem.LastImpactContactNormal.LengthSquared() > 0.9f);
    }

    [Fact]
    public void StaticArenaCollision_ReusesEntityQueryBufferAfterWarmup()
    {
        const int warmupTicks = 32;
        const int measuredTicks = 128;
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        Entity ship = entities.Spawn("ship_scout");
        ship.SetComponent(new ShipStructureComponent(StarterShipFactory.Create(content.Blocks)));
        ship.GetComponent<TransformComponent>().Position = new Vector3(100f, 100f, 100f);

        var obstacle = new DebugArenaPrimitive(
            "allocation_test_obstacle",
            Vector3.Zero,
            new Vector3(2f),
            Quaternion.Identity,
            new Vector4(0.9f, 0.2f, 0.2f, 1f),
            IsObstacle: true);
        var collisionSystem = new StaticBoxCollisionSystem([obstacle]);

        for (int tick = 0; tick < warmupTicks; tick++)
            collisionSystem.Update(entities, 1f / 60f);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        int finalBodyCount = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int tick = 0; tick < measuredTicks; tick++)
        {
            collisionSystem.Update(entities, 1f / 60f);
            finalBodyCount = collisionSystem.LastShipCollisionProxyCount;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(1, finalBodyCount);
        Assert.True(allocated <= 64,
            $"Static arena collision allocated {allocated} managed bytes across " +
            $"{measuredTicks} warmed-up ticks; expected a reused entity query buffer.");
    }

    [Fact]
    public void AuthoritativeSimulation_SweepsWholeShipProxyAndCalculatesAggregateDamage()
    {
        GameContent content = ContentLoader.Load();
        EntityManager entities = content.CreateEntityManager();
        Entity ship = entities.Spawn("ship_scout");
        BlockStructure structure = StarterShipFactory.Create(content.Blocks);
        ship.SetComponent(new ShipStructureComponent(structure));

        TransformComponent transform = ship.GetComponent<TransformComponent>();
        PhysicsComponent physics = ship.GetComponent<PhysicsComponent>();
        transform.Position = new Vector3(0f, 2f, 0f);
        physics.LinearVelocity = new Vector3(0f, 0f, -100f);

        int hullBefore = structure.Stats.TotalHealth;
        // Исключаем ShipControlSystem: тест задаёт начальную скорость напрямую,
        // чтобы проверить непрерывный collision pass на заведомо большом перемещении.
        var collisionSystem = new StaticBoxCollisionSystem();
        var systems = new EntitySystemRunner();
        systems.Add(new KinematicMovementSystem());
        systems.Add(collisionSystem);

        systems.Update(entities, 1f);

        // Финишная стена расположена на Z=-52. Корабль должен остановить swept SAT,
        // хотя за один тик без collision он пролетел бы далеко за границы полигона.
        // Стена находится перед носом (-Z), поэтому учитываем именно носовой
        // вылет, а не кормовой габарит (там теперь установлен реверсный двигатель).
        float requiredMinimumZ = -52f + 0.5f
            - structure.Stats.BoundsMin.Z
            - 0.05f;
        Assert.True(transform.Position.Z >= requiredMinimumZ);
        Assert.True(transform.Position.Z < 0f);

        // Проверяем скорость именно в реальной точке контакта конкретного convex-блока.
        // Для асимметричного корпуса линейная скорость центра может не отражать направление
        // движения контактной точки из-за полученного углового импульса.
        Assert.True(
            Vector3.Dot(
                collisionSystem.LastImpactContactVelocity,
                collisionSystem.LastImpactContactNormal) > 0f,
            $"Фактическая точка контакта должна отскакивать по нормали; " +
            $"point={collisionSystem.LastImpactContactPoint}, normal={collisionSystem.LastImpactContactNormal}, " +
            $"velocity={collisionSystem.LastImpactContactVelocity}.");
        Assert.Equal(1, collisionSystem.LastShipCollisionProxyCount);
        Assert.True(
            collisionSystem.LastImpactDamageClosingSpeed >= 2f,
            $"Expected aggregate impact damage: damage={collisionSystem.LastImpactDamage}, " +
            $"energy={collisionSystem.LastImpactEnergy}, closing={collisionSystem.LastImpactClosingSpeed}.");
        Assert.True(collisionSystem.LastImpactEnergy >= 1_500f);
        Assert.True(collisionSystem.LastImpactDamage > 0);

        // Урон пока рассчитывается для всего корпуса и не распределяется по блокам.
        Assert.Equal(hullBefore, structure.Stats.TotalHealth);
    }
}
