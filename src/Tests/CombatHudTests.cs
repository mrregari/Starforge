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

        long weaponInstanceId = 0;
        foreach (SpatialBlock block in scene.Ship.EnumerateSpatialBlocks())
        {
            if (scene.Ship.IsLegacySpatialBlock(block.InstanceId) && block.Block.Id == weaponId)
            {
                weaponInstanceId = block.InstanceId;
                break;
            }
        }

        Assert.NotEqual(0, weaponInstanceId);
        Assert.True(scene.Ship.TryRemoveSpatialBlock(weaponInstanceId));
        Assert.Equal(3, scene.WeaponModuleCount);
    }
}
