using System.Numerics;
using Engine.Entities;
using GameShared.Components;
using GameShared.Content;
using GameShared.World;
using Starforge.Server.World;
using Xunit;

namespace Starforge.Tests;

public sealed class HomeSectorReturnTests
{
    [Fact]
    public void ReturnToHome_MovesSavedShipAndResetsPositionAndMotion()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);
        SectorRuntime home = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
        SectorRuntime savedSector = runtimes.GetOrCreate(GalaxyRegistry.PositiveZSectorId);

        Entity ship = savedSector.Entities.Spawn("ship_scout");
        ship.SetComponent(new ShipStructureComponent(StarterShipFactory.Create(content.Blocks)));
        var shipId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        ship.SetComponent(new ShipOwnershipComponent(shipId, ownerId));
        savedSector.Sectors.Register(ship, savedSector.Id);

        TransformComponent transform = ship.GetComponent<TransformComponent>();
        transform.Position = new Vector3(120f, 35f, -240f);
        transform.Rotation = Quaternion.CreateFromYawPitchRoll(0.7f, -0.3f, 0.2f);

        PhysicsComponent physics = ship.GetComponent<PhysicsComponent>();
        physics.LinearVelocity = new Vector3(4f, -2f, 8f);
        physics.AngularVelocity = new Vector3(0.4f, 0.2f, -0.1f);
        ship.GetComponent<ShipControlComponent>().SetInput(
            new ShipControlState(Throttle: 1f, Pitch: 0.5f, Yaw: -0.5f, Roll: 0.2f));

        Vector3 spawnPosition = new(0f, 2f, 0f);
        SectorRuntime returned = HomeSectorReturnService.ReturnToHome(
            runtimes, savedSector, ship, spawnPosition);

        Assert.Same(home, returned);
        Assert.False(savedSector.Entities.TryGet(ship.Id, out _));
        Assert.False(savedSector.Sectors.TryGetSector(ship.Id, out _));
        Assert.True(home.Entities.TryGet(ship.Id, out Entity? homeShip));
        Assert.Same(ship, homeShip);
        Assert.True(home.Sectors.TryGetSector(ship.Id, out SectorId homeSectorId));
        Assert.Equal(GalaxyRegistry.HomeSectorId, homeSectorId);

        Assert.Equal(shipId, ship.GetComponent<ShipOwnershipComponent>().ShipId);
        Assert.Equal(ownerId, ship.GetComponent<ShipOwnershipComponent>().OwnerPlayerId);
        Assert.Equal(spawnPosition, transform.Position);
        Assert.Equal(Quaternion.Identity, transform.Rotation);
        Assert.Equal(Vector3.Zero, physics.LinearVelocity);
        Assert.Equal(Vector3.Zero, physics.AngularVelocity);
        Assert.Equal(ShipControlState.Neutral, ship.GetComponent<ShipControlComponent>().Input);
    }

    [Fact]
    public void ReturnToHome_WhenAlreadyHomeKeepsEntityAndResetsMotion()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);
        SectorRuntime home = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);

        Entity ship = home.Entities.Spawn("ship_scout");
        ship.SetComponent(new ShipStructureComponent(StarterShipFactory.Create(content.Blocks)));
        ship.SetComponent(new ShipOwnershipComponent(Guid.NewGuid(), Guid.NewGuid()));
        home.Sectors.Register(ship, home.Id);
        ship.GetComponent<PhysicsComponent>().LinearVelocity = Vector3.UnitZ * 5f;

        Vector3 spawnPosition = new(12f, 2f, 12f);
        SectorRuntime returned = HomeSectorReturnService.ReturnToHome(
            runtimes, home, ship, spawnPosition);

        Assert.Same(home, returned);
        Assert.True(home.Entities.TryGet(ship.Id, out Entity? stillPresent));
        Assert.Same(ship, stillPresent);
        Assert.Equal(1, home.Entities.Count);
        Assert.Equal(spawnPosition, ship.GetComponent<TransformComponent>().Position);
        Assert.Equal(Vector3.Zero, ship.GetComponent<PhysicsComponent>().LinearVelocity);
    }
}
