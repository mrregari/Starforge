using System.Numerics;
using Engine.Entities;
using GameShared.Components;
using GameShared.Content;
using GameShared.World;
using Starforge.Server.World;
using Xunit;

namespace Starforge.Tests;

public sealed class ProjectileSimulationTests
{
    [Fact]
    public void ProjectileAdvance_ClipsSegmentToRemainingWeaponRange()
    {
        var projectile = new ProjectileComponent(
            shooterEntityId: 10,
            shooterPlayerId: Guid.NewGuid(),
            weaponInstanceId: 24,
            weaponGroup: 3,
            damage: 12f,
            maximumRange: 5f,
            maximumLifetimeSeconds: 2f,
            initialPosition: Vector3.Zero);

        ProjectileStep step = projectile.Advance(
            new Vector3(8f, 0f, 0f),
            deltaSeconds: 0.1f);

        Assert.Equal(Vector3.Zero, step.Origin);
        Assert.Equal(Vector3.UnitX, step.Direction);
        Assert.Equal(5f, step.Distance);
        Assert.Equal(new Vector3(5f, 0f, 0f), step.EndPosition);
        Assert.True(step.Expired);
        Assert.Equal(0f, projectile.RemainingRange);
        Assert.Equal(1.9f, projectile.RemainingLifetimeSeconds, 4);
    }

    [Fact]
    public void ProjectileAdvance_ClipsSegmentToRemainingLifetime()
    {
        var projectile = new ProjectileComponent(
            shooterEntityId: 10,
            shooterPlayerId: Guid.NewGuid(),
            weaponInstanceId: 24,
            weaponGroup: 3,
            damage: 12f,
            maximumRange: 1_000f,
            maximumLifetimeSeconds: 0.1f,
            initialPosition: Vector3.Zero);

        ProjectileStep step = projectile.Advance(
            new Vector3(100f, 0f, 0f),
            deltaSeconds: 0.25f);

        Assert.Equal(40f, step.Distance, 4);
        Assert.Equal(new Vector3(40f, 0f, 0f), step.EndPosition);
        Assert.True(step.Expired);
        Assert.Equal(0f, projectile.RemainingLifetimeSeconds);
        Assert.Equal(960f, projectile.RemainingRange, 4);
    }

    [Fact]
    public void ProjectileComponent_RejectsInvalidOwnershipAndBallistics()
    {
        Guid playerId = Guid.NewGuid();

        Assert.Throws<ArgumentOutOfRangeException>(() => new ProjectileComponent(
            0, playerId, 1, 1, 1f, 10f, 1f, Vector3.Zero));
        Assert.Throws<ArgumentException>(() => new ProjectileComponent(
            1, Guid.Empty, 1, 1, 1f, 10f, 1f, Vector3.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProjectileComponent(
            1, playerId, 1, 10, 1f, 10f, 1f, Vector3.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProjectileComponent(
            1, playerId, 1, 1, 0f, 10f, 1f, Vector3.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProjectileComponent(
            1, playerId, 1, 1, 1f, 10f, 0.01f, Vector3.Zero));
    }

    [Fact]
    public void ProjectileSimulation_StopsAtDynamicAsteroidConvexCollider()
    {
        GameContent content = ContentLoader.Load();
        var runtimes = new SectorRuntimeManager(
            GalaxyRegistry.CreateDevelopmentRegistry(),
            content);
        SectorRuntime runtime = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
        Entity asteroid = runtime.Entities.Query<AsteroidComponent, DynamicColliderComponent>()
            .OrderBy(entity => entity.Id)
            .First();
        TransformComponent asteroidTransform = asteroid.GetComponent<TransformComponent>();
        AsteroidComponent asteroidState = asteroid.GetComponent<AsteroidComponent>();

        Vector3 direction = Vector3.Normalize(
            Vector3.Transform(Vector3.UnitX, asteroidTransform.Rotation));
        Vector3 projectileStart = asteroidTransform.Position - direction * 10f;
        Vector3 projectileEnd = asteroidTransform.Position + direction * 10f;
        int reserveBefore = asteroidState.RemainingReserve;

        Entity projectile = SectorEntityLifecycleService.Spawn(
            runtime,
            "projectile_slug",
            entity =>
            {
                entity.GetComponent<TransformComponent>().Position = projectileStart;
                entity.SetComponent(new ProjectileComponent(
                    shooterEntityId: long.MaxValue,
                    shooterPlayerId: Guid.NewGuid(),
                    weaponInstanceId: 1,
                    weaponGroup: 1,
                    damage: 10f,
                    maximumRange: 100f,
                    maximumLifetimeSeconds: 2f,
                    initialPosition: projectileStart));
            });
        projectile.GetComponent<TransformComponent>().Position = projectileEnd;

        ProjectileImpact[] shipImpacts = runtime.Projectiles.Update(runtime, 0.1f);

        Assert.Empty(shipImpacts);
        Assert.False(runtime.Entities.TryGet(projectile.Id, out _));
        Assert.True(runtime.Entities.TryGet(asteroid.Id, out _));
        Assert.Equal(reserveBefore, asteroidState.RemainingReserve);
        Assert.Equal(
            AsteroidComponent.DefaultMaximumIntegrity - 10,
            asteroidState.RemainingIntegrity);

        Entity impactEffect = Assert.Single(runtime.Entities.Query<CombatEffectComponent>());
        Assert.Equal(CombatEffectKind.ProjectileImpact,
            impactEffect.GetComponent<CombatEffectComponent>().Kind);

        Vector3 expectedContact = asteroidTransform.Position - direction * 1.06f;
        Vector3 actualContact = impactEffect.GetComponent<TransformComponent>().Position;
        Assert.InRange(Vector3.Distance(expectedContact, actualContact), 0f, 0.02f);
    }


    [Fact]
    public void ProjectileSimulation_FracturesAsteroidShellAndPreservesMineableOreCore()
    {
        GameContent content = ContentLoader.Load();
        var runtimes = new SectorRuntimeManager(
            GalaxyRegistry.CreateDevelopmentRegistry(),
            content);
        SectorRuntime runtime = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
        Entity asteroid = runtime.Entities.Query<AsteroidComponent, DynamicColliderComponent>()
            .OrderBy(entity => entity.Id)
            .First();
        TransformComponent asteroidTransform = asteroid.GetComponent<TransformComponent>();
        AsteroidComponent asteroidState = asteroid.GetComponent<AsteroidComponent>();
        Vector3 initialScale = asteroidTransform.Scale;
        Vector3 direction = Vector3.Normalize(
            Vector3.Transform(Vector3.UnitX, asteroidTransform.Rotation));
        Vector3 projectileStart = asteroidTransform.Position - direction * 10f;
        Vector3 projectileEnd = asteroidTransform.Position + direction * 10f;
        int reserveBefore = asteroidState.RemainingReserve;

        for (int shot = 0; shot < AsteroidComponent.DefaultMaximumIntegrity / 10; shot++)
        {
            Entity projectile = SectorEntityLifecycleService.Spawn(
                runtime,
                "projectile_slug",
                entity =>
                {
                    entity.GetComponent<TransformComponent>().Position = projectileStart;
                    entity.SetComponent(new ProjectileComponent(
                        shooterEntityId: long.MaxValue,
                        shooterPlayerId: Guid.NewGuid(),
                        weaponInstanceId: shot + 1,
                        weaponGroup: 1,
                        damage: 10f,
                        maximumRange: 100f,
                        maximumLifetimeSeconds: 2f,
                        initialPosition: projectileStart));
                });
            projectile.GetComponent<TransformComponent>().Position = projectileEnd;

            Assert.Empty(runtime.Projectiles.Update(runtime, 0.1f));
            Assert.False(runtime.Entities.TryGet(projectile.Id, out _));
            Assert.Equal(
                AsteroidComponent.DefaultMaximumIntegrity - ((shot + 1) * 10),
                asteroidState.RemainingIntegrity);

            if (shot < 9)
                Assert.True(asteroid.HasComponent<DynamicColliderComponent>());
        }

        Assert.True(asteroidState.IsFractured);
        Assert.True(runtime.Entities.TryGet(asteroid.Id, out _));
        Assert.False(asteroid.HasComponent<DynamicColliderComponent>());
        Assert.Equal(initialScale * AsteroidComponent.FracturedScaleMultiplier, asteroidTransform.Scale);
        Assert.Equal(reserveBefore, asteroidState.RemainingReserve);

        // A fractured core still supports the existing dedicated mining path.
        Assert.Equal(25, asteroidState.Extract(25));
        Assert.Equal(reserveBefore - 25, asteroidState.RemainingReserve);
    }

}
