using Engine.Structures;
using Engine.World;
using GameShared.Content;
using Starforge.Client;
using Xunit;

namespace Starforge.Tests;

public sealed class CombatHudTests
{
    [Fact]
    public void HudReportsHullCoreAndInstalledWeaponModules()
    {
        GameContent content = ContentLoader.Load();
        var scene = new ShipBuilderScene(content.Blocks);

        Assert.Equal(scene.Ship.Stats.TotalHealth, scene.HullHealth);
        Assert.Equal(scene.Ship.Stats.MaxHealth, scene.HullMaxHealth);
        Assert.True(scene.CoreHealth > 0);
        Assert.Equal(
            (int)content.Blocks.DefaultCore.GetMaximumHealth(BlockDimensions.Unit),
            scene.CoreMaxHealth);
        Assert.Equal(4, scene.WeaponModuleCount);
    }

    [Fact]
    public void HudInvalidatesWeaponCountWhenShipGeometryChanges()
    {
        GameContent content = ContentLoader.Load();
        var scene = new ShipBuilderScene(content.Blocks);
        ushort weaponId = content.Blocks.Get("block_weapon").Id;
        Assert.Equal(4, scene.WeaponModuleCount);

        bool removedWeapon = false;
        for (int z = 0; z < scene.Ship.Grid.SizeZ && !removedWeapon; z++)
        for (int y = 0; y < scene.Ship.Grid.SizeY && !removedWeapon; y++)
        for (int x = 0; x < scene.Ship.Grid.SizeX && !removedWeapon; x++)
        {
            if (scene.Ship.Grid.GetBlock(x, y, z).Id != weaponId)
                continue;

            Assert.Equal(DamageOutcome.Destroyed, scene.Ship.DamageBlock(x, y, z, int.MaxValue));
            removedWeapon = true;
        }

        Assert.True(removedWeapon);
        Assert.Equal(3, scene.WeaponModuleCount);
    }
}
