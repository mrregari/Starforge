using System.Numerics;
using Engine.Entities;
using GameShared.Components;
using GameShared.Content;
using GameShared.World;
using Starforge.Server.World;
using Xunit;

namespace Starforge.Tests;

public sealed class SectorRuntimeTests
{
    [Fact]
    public void SectorRuntimeManager_CreatesRuntimeOnDemandAndTracksActivePlayers()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);

        SectorRuntime home = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
        Assert.Equal(1, runtimes.LoadedRuntimeCount);
        Assert.Equal(0, runtimes.ActiveRuntimeCount);
        Assert.False(home.IsActive);
        Assert.Empty(home.Entities.All);

        SectorRuntime destination = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
        Assert.NotSame(home, destination);
        Assert.NotSame(home.Entities, destination.Entities);
        Assert.NotSame(home.Systems, destination.Systems);
        Assert.Equal(2, runtimes.LoadedRuntimeCount);

        runtimes.AttachPlayer(home);
        runtimes.AttachPlayer(home);
        Assert.True(home.IsActive);
        Assert.Equal(2, home.ConnectedPlayerCount);
        Assert.Equal(1, runtimes.ActiveRuntimeCount);

        runtimes.MovePlayer(home, destination);
        Assert.Equal(1, home.ConnectedPlayerCount);
        Assert.Equal(1, destination.ConnectedPlayerCount);
        Assert.Equal(2, runtimes.ActiveRuntimeCount);

        runtimes.DetachPlayer(home);
        runtimes.DetachPlayer(destination);
        Assert.False(home.IsActive);
        Assert.False(destination.IsActive);
        Assert.Equal(0, runtimes.ActiveRuntimeCount);
        Assert.Equal(2, runtimes.LoadedRuntimeCount);
    }

    [Fact]
    public void SectorRuntimeManager_RejectsUnknownSectorAndForeignRuntime()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);

        Assert.Throws<KeyNotFoundException>(() => runtimes.GetOrCreate(SectorId.New()));

        var otherManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime foreign = otherManager.GetOrCreate(GalaxyRegistry.HomeSectorId);
        Assert.Throws<InvalidOperationException>(() => runtimes.AttachPlayer(foreign));
    }

    [Fact]
    public void SectorRuntime_EntitiesRemainIsolatedBetweenSectorContexts()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);
        SectorRuntime home = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
        SectorRuntime destination = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);

        Entity ship = home.Entities.Spawn("ship_scout");
        ship.GetComponent<TransformComponent>().Position = new Vector3(1f, 2f, 3f);
        home.Sectors.Register(ship, home.Id);

        long shipId = ship.Id;
        Assert.True(home.Entities.TryTransferTo(destination.Entities, shipId));
        home.Sectors.RemoveEntity(shipId);
        destination.Sectors.Register(ship, destination.Id);

        Assert.False(home.Entities.TryGet(shipId, out _));
        Assert.True(destination.Entities.TryGet(shipId, out Entity? moved));
        Assert.Same(ship, moved);
        Assert.Equal(home.Id, home.Descriptor.Id);
        Assert.Equal(destination.Id, moved!.GetComponent<SectorComponent>().Id);
        Assert.Equal(new Vector3(1f, 2f, 3f), moved.GetComponent<TransformComponent>().Position);
        Assert.Empty(home.Sectors.GetEntityIds(home.Id));
        Assert.Contains(shipId, destination.Sectors.GetEntityIds(destination.Id));
    }
}
