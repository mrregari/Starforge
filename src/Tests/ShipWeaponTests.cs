using System.Diagnostics;
using System.Numerics;
using Engine.Entities;
using Engine.Parameters;
using Engine.Structures;
using GameShared.Components;
using GameShared.Content;
using GameShared.Networking;
using Starforge.Server.World;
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
            group: 4,
            projectileSpeed: 480f);

        Assert.Equal(18f, weapon.Damage);
        Assert.Equal(240f, weapon.Range);
        Assert.Equal(4f, weapon.ShotsPerSecond);
        Assert.Equal(-Vector3.UnitZ, weapon.MuzzleDirection);
        Assert.Equal(new Vector3(0f, 0f, -0.5f), weapon.MuzzleOffset);
        Assert.Equal(12f, weapon.AimToleranceDegrees);
        Assert.Equal(4, weapon.Group);
        Assert.Equal(480f, weapon.ProjectileSpeed);

        Assert.Throws<ArgumentOutOfRangeException>(() => new ShipWeaponComponent(damage: 0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShipWeaponComponent(range: float.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShipWeaponComponent(shotsPerSecond: 21f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShipWeaponComponent(projectileSpeed: 0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShipWeaponComponent(projectileSpeed: float.PositiveInfinity));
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
        Assert.Equal(120f, weapon.ProjectileSpeed);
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
            Assert.Equal(120f, weapon.ProjectileSpeed);
            Assert.Equal(-Vector3.UnitZ, weapon.MuzzleDirection);
            Assert.True(float.IsFinite(weapon.MuzzlePosition.X));
            Assert.True(float.IsFinite(weapon.MuzzlePosition.Y));
            Assert.True(float.IsFinite(weapon.MuzzlePosition.Z));
        });
    }

    [Fact]
    public void WeaponGroupOverridesArePerInstanceAndPersistWhenPublishedAndSaved()
    {
        GameContent content = ContentLoader.Load();
        BlockStructure builder = StarterShipFactory.Create(content.Blocks);
        var ship = new ShipStructureComponent(builder);
        ShipWeaponInstance selected = ship.GetWeapons()[0];

        Assert.True(builder.SetSpatialBlockParameter(
            selected.InstanceId,
            ShipStructureComponent.ShipWeaponGroupParameterName,
            ParameterValue.Number(4)));

        IReadOnlyList<ShipWeaponInstance> reassigned = ship.GetWeapons();
        Assert.Equal(4, Assert.Single(reassigned, weapon => weapon.InstanceId == selected.InstanceId).Group);
        Assert.Equal(3, reassigned.Count(weapon => weapon.Group == 1));

        var published = new BlockStructure(
            "published",
            builder.Grid.SizeX,
            builder.Grid.SizeY,
            builder.Grid.SizeZ,
            content.Blocks);
        Assert.True(published.TryReplaceContentsFrom(builder));
        Assert.Equal(4, Assert.Single(new ShipStructureComponent(published).GetWeapons(),
            weapon => weapon.InstanceId == selected.InstanceId).Group);

        ShipStructureSnapshot snapshot = SectorSnapshotService.CaptureBuilderRoom(builder);
        BlockStructure restored = SectorSnapshotService.RestoreBuilderRoom(snapshot, content.Blocks, "restored");
        IReadOnlyList<ShipWeaponInstance> restoredWeapons = new ShipStructureComponent(restored).GetWeapons();
        Assert.Single(restoredWeapons, weapon => weapon.Group == 4);
        Assert.Equal(3, restoredWeapons.Count(weapon => weapon.Group == 1));
    }

    [Fact]
    public void WeaponGroupAssignmentCommandValidatesGridAndSpatialTargets()
    {
        var legacyCommand = new ClientWeaponGroupAssignmentCommand(
            NetworkMessageTypes.SetWeaponGroup,
            RequestId: 10,
            LegacyCells: [new BlockCell(4, 4, 4)],
            SpatialInstanceIds: [],
            Group: 3);
        var spatialCommand = new ClientWeaponGroupAssignmentCommand(
            NetworkMessageTypes.SetWeaponGroup,
            RequestId: 11,
            LegacyCells: [],
            SpatialInstanceIds: [17, 18],
            Group: 8);

        Assert.True(legacyCommand.IsValid);
        Assert.True(spatialCommand.IsValid);
        Assert.False((spatialCommand with { Group = 10 }).IsValid);
        Assert.False((legacyCommand with { LegacyCells = [new BlockCell(4, 4, 4), new BlockCell(4, 4, 4)] }).IsValid);
        Assert.False((legacyCommand with { LegacyCells = [], SpatialInstanceIds = [] }).IsValid);
        Assert.False((spatialCommand with { SpatialInstanceIds = [17, 17] }).IsValid);
    }

    [Fact]
    public void WeaponSalvoConsumesAllReadyModulesFromTheSelectedGroup()
    {
        GameContent content = ContentLoader.Load();
        BlockStructure structure = StarterShipFactory.Create(content.Blocks);
        var ship = new ShipStructureComponent(structure);
        long now = Stopwatch.GetTimestamp();

        Assert.True(ship.TryConsumeWeaponSalvo(
            group: 1,
            localAimPoint: new Vector3(0f, 0f, -50f),
            timestamp: now,
            out ShipWeaponShot[] salvo));

        Assert.Equal(4, salvo.Length);
        Assert.Equal(4, salvo.Select(shot => shot.Weapon.InstanceId).Distinct().Count());
        Assert.All(salvo, shot =>
        {
            Vector3 expectedDirection =
                Vector3.Normalize(new Vector3(0f, 0f, -50f) - shot.Weapon.MuzzlePosition);
            Assert.True(Vector3.Distance(expectedDirection, shot.LocalDirection) < 1e-5f);
            Assert.Equal(1, shot.Weapon.Group);
        });

        Assert.False(ship.TryConsumeWeaponSalvo(
            group: 1,
            localAimPoint: new Vector3(0f, 0f, -50f),
            timestamp: now,
            out ShipWeaponShot[] coolingSalvo));
        Assert.Empty(coolingSalvo);

        long halfSecondLater = now + Stopwatch.Frequency / 2;
        Assert.True(ship.TryConsumeWeaponSalvo(
            group: 1,
            localAimPoint: new Vector3(0f, 0f, -50f),
            timestamp: halfSecondLater,
            out ShipWeaponShot[] reloadedSalvo));
        Assert.Equal(4, reloadedSalvo.Length);
    }

    [Fact]
    public void WeaponGroupsAreValidatedBeforeCooldownIsReserved()
    {
        GameContent content = ContentLoader.Load();
        BlockStructure structure = StarterShipFactory.Create(content.Blocks);
        var ship = new ShipStructureComponent(structure);
        long now = Stopwatch.GetTimestamp();

        Assert.False(ship.TryConsumeWeaponSalvo(
            group: 9,
            localAimPoint: new Vector3(0f, 0f, -50f),
            timestamp: now,
            out ShipWeaponShot[] invalidSalvo));
        Assert.Empty(invalidSalvo);

        Assert.True(ship.TryConsumeWeaponSalvo(
            group: 1,
            localAimPoint: new Vector3(50f, 0f, 0f),
            timestamp: now,
            out ShipWeaponShot[] validSalvo));
        Assert.NotEmpty(validSalvo);
    }
}
