using System.Diagnostics;
using System.Numerics;
using Engine.Entities;
using Engine.Structures;
using GameShared.Components;
using GameShared.Content;
using Xunit;

namespace Starforge.Tests;

public sealed class ShipWeaponTests
{
    [Fact]
    public void ShipWeaponComponent_NormalizesMuzzleDirectionAndValidatesPrototypeValues()
    {
        var weapon = new ShipWeaponComponent(
            damage: 18f,
            range: 240f,
            shotsPerSecond: 4f,
            muzzleDirection: new Vector3(0f, 0f, -2f),
            muzzleOffset: new Vector3(0f, 0f, -0.5f),
            aimToleranceDegrees: 12f,
            group: 4);

        Assert.Equal(18f, weapon.Damage);
        Assert.Equal(240f, weapon.Range);
        Assert.Equal(4f, weapon.ShotsPerSecond);
        Assert.Equal(-Vector3.UnitZ, weapon.MuzzleDirection);
        Assert.Equal(new Vector3(0f, 0f, -0.5f), weapon.MuzzleOffset);
        Assert.Equal(12f, weapon.AimToleranceDegrees);
        Assert.Equal(4, weapon.Group);

        Assert.Throws<ArgumentOutOfRangeException>(() => new ShipWeaponComponent(damage: 0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShipWeaponComponent(range: float.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShipWeaponComponent(shotsPerSecond: 21f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShipWeaponComponent(muzzleDirection: Vector3.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShipWeaponComponent(aimToleranceDegrees: 181f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShipWeaponComponent(group: 10));
    }

    [Fact]
    public void WeaponPrototypeProvidesTheConfiguredModuleProfile()
    {
        GameContent content = ContentLoader.Load();
        BlockDefinition definition = content.Blocks.Get("block_weapon");
        ShipWeaponComponent weapon = Assert.IsType<ShipWeaponComponent>(definition.Weapon);

        Assert.Equal(10f, weapon.Damage);
        Assert.Equal(100f, weapon.Range);
        Assert.Equal(2f, weapon.ShotsPerSecond);
        Assert.Equal(1, weapon.Group);
        Assert.Equal(-Vector3.UnitZ, weapon.MuzzleDirection);
    }

    [Fact]
    public void ShipStructureBuildsWeaponInstancesFromInstalledBlockGeometry()
    {
        GameContent content = ContentLoader.Load();
        BlockStructure structure = StarterShipFactory.Create(content.Blocks);
        var ship = new ShipStructureComponent(structure);

        IReadOnlyList<ShipWeaponInstance> weapons = ship.GetWeapons();

        Assert.Equal(4, weapons.Count);
        Assert.Equal(weapons.Count, weapons.Select(weapon => weapon.InstanceId).Distinct().Count());
        Assert.All(weapons, weapon =>
        {
            Assert.True(weapon.InstanceId > 0);
            Assert.Equal(1, weapon.Group);
            Assert.Equal(10f, weapon.Damage);
            Assert.Equal(100f, weapon.Range);
            Assert.Equal(2f, weapon.ShotsPerSecond);
            Assert.Equal(-Vector3.UnitZ, weapon.MuzzleDirection);
            Assert.True(float.IsFinite(weapon.MuzzlePosition.X));
            Assert.True(float.IsFinite(weapon.MuzzlePosition.Y));
            Assert.True(float.IsFinite(weapon.MuzzlePosition.Z));
        });
    }

    [Fact]
    public void WeaponCooldownIsTrackedPerInstalledModuleAndSelectedRoundRobin()
    {
        GameContent content = ContentLoader.Load();
        BlockStructure structure = StarterShipFactory.Create(content.Blocks);
        var ship = new ShipStructureComponent(structure);
        long now = Stopwatch.GetTimestamp();
        var firedIds = new HashSet<long>();

        for (int shot = 0; shot < 4; shot++)
        {
            Assert.True(ship.TryConsumeNextWeaponFire(
                group: 1,
                localAimPoint: new Vector3(0f, 0f, -1000f),
                timestamp: now,
                out ShipWeaponInstance weapon,
                out Vector3 localShotDirection));

            Assert.True(firedIds.Add(weapon.InstanceId));
            Vector3 expectedDirection =
                Vector3.Normalize(new Vector3(0f, 0f, -1000f) - weapon.MuzzlePosition);
            Assert.True(Vector3.Distance(expectedDirection, localShotDirection) < 1e-5f);
        }

        Assert.False(ship.TryConsumeNextWeaponFire(
            group: 1,
            localAimPoint: new Vector3(0f, 0f, -1000f),
            timestamp: now,
            out _,
            out _));

        long halfSecondLater = now + Stopwatch.Frequency / 2;
        Assert.True(ship.TryConsumeNextWeaponFire(
            group: 1,
            localAimPoint: new Vector3(0f, 0f, -1000f),
            timestamp: halfSecondLater,
            out ShipWeaponInstance readyWeapon,
            out _));
        Assert.Contains(readyWeapon.InstanceId, firedIds);
    }

    [Fact]
    public void WeaponGroupsAreValidatedBeforeCooldownIsReserved()
    {
        GameContent content = ContentLoader.Load();
        BlockStructure structure = StarterShipFactory.Create(content.Blocks);
        var ship = new ShipStructureComponent(structure);
        long now = Stopwatch.GetTimestamp();

        Assert.False(ship.TryConsumeNextWeaponFire(
            group: 9,
            localAimPoint: new Vector3(0f, 0f, -1000f),
            timestamp: now,
            out _,
            out _));

        Assert.True(ship.TryConsumeNextWeaponFire(
            group: 1,
            localAimPoint: new Vector3(1000f, 0f, 0f),
            timestamp: now,
            out _,
            out _));
    }
}
