using System.Numerics;
using GameShared.Components;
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
}
