using GameShared.Components;
using Xunit;

namespace Starforge.Tests;

public sealed class AsteroidCargoComponentTests
{
    [Fact]
    public void Asteroid_ExtractionClampsAtRemainingReserve()
    {
        var asteroid = new AsteroidComponent("iron_ore", maximumReserve: 40, remainingReserve: 12);

        Assert.Equal(10, asteroid.Extract(10));
        Assert.Equal(2, asteroid.RemainingReserve);
        Assert.Equal(2, asteroid.Extract(20));
        Assert.Equal(0, asteroid.RemainingReserve);
        Assert.Equal(0, asteroid.Extract(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => asteroid.Extract(0));
    }

    [Fact]
    public void Cargo_RemoveResourceClampsAndRemovesEmptyResourceEntries()
    {
        var cargo = new ShipCargoComponent(30);
        Assert.Equal(20, cargo.AddResource("iron_ore", 20));

        Assert.Equal(7, cargo.RemoveResource("iron_ore", 7));
        Assert.Equal(13, cargo.Resources["iron_ore"]);
        Assert.Equal(13, cargo.RemoveResource("iron_ore", 100));
        Assert.False(cargo.Resources.ContainsKey("iron_ore"));
        Assert.Equal(0, cargo.RemoveResource("iron_ore", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => cargo.RemoveResource("iron_ore", 0));
        Assert.Throws<ArgumentException>(() => cargo.RemoveResource("bad id", 1));
    }

    [Fact]
    public void StationStorage_RemoveResourceClampsAndRemovesEmptyEntries()
    {
        var storage = new StationStorageComponent(50);
        Assert.Equal(30, storage.AddResource("iron_ore", 30));

        Assert.Equal(10, storage.RemoveResource("iron_ore", 10));
        Assert.Equal(20, storage.Resources["iron_ore"]);
        Assert.Equal(20, storage.RemoveResource("iron_ore", 100));
        Assert.False(storage.Resources.ContainsKey("iron_ore"));
        Assert.Equal(0, storage.RemoveResource("iron_ore", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => storage.RemoveResource("iron_ore", 0));
        Assert.Throws<ArgumentException>(() => storage.RemoveResource("bad id", 1));
    }

    [Fact]
    public void Cargo_SeparatesResourcesAndNeverExceedsCapacity()
    {
        var cargo = new ShipCargoComponent(30);

        Assert.Equal(20, cargo.AddResource("iron_ore", 20));
        Assert.Equal(10, cargo.AddResource("copper_ore", 15));
        Assert.Equal(30, cargo.UsedCapacity);
        Assert.Equal(0, cargo.FreeCapacity);
        Assert.Equal(0, cargo.AddResource("iron_ore", 1));
        Assert.Equal(20, cargo.Resources["iron_ore"]);
        Assert.Equal(10, cargo.Resources["copper_ore"]);
    }

    [Fact]
    public void Cargo_RejectsInvalidResourceIdentifiers()
    {
        var cargo = new ShipCargoComponent();
        Assert.Throws<ArgumentException>(() => cargo.AddResource("iron ore", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShipCargoComponent(0));
    }

    [Fact]
    public void Asteroid_ImpactDamageReducesShellIntegrityWithoutConsumingOre()
    {
        var asteroid = new AsteroidComponent(maximumReserve: 40, remainingReserve: 12);

        Assert.False(asteroid.IsFractured);
        Assert.False(asteroid.ApplyImpactDamage(9.2f));
        Assert.Equal(90, asteroid.RemainingIntegrity);
        Assert.Equal(12, asteroid.RemainingReserve);

        Assert.Throws<ArgumentOutOfRangeException>(() => asteroid.ApplyImpactDamage(0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => asteroid.ApplyImpactDamage(float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => asteroid.ApplyImpactDamage(float.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => asteroid.ApplyImpactDamage(100_001f));
    }

    [Fact]
    public void Asteroid_FracturedShellKeepsOreExtractable()
    {
        var asteroid = new AsteroidComponent();

        Assert.True(asteroid.ApplyImpactDamage(AsteroidComponent.DefaultMaximumIntegrity));
        Assert.True(asteroid.IsFractured);
        Assert.Equal(0, asteroid.RemainingIntegrity);
        Assert.Equal(AsteroidComponent.DefaultMaximumReserve, asteroid.RemainingReserve);
        Assert.True(asteroid.ApplyImpactDamage(1f));

        Assert.Equal(25, asteroid.Extract(25));
        Assert.Equal(AsteroidComponent.DefaultMaximumReserve - 25, asteroid.RemainingReserve);
    }

}
