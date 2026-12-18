using System.Numerics;
using Engine.Entities;
using Engine.Prototypes;
using GameShared.Components;
using GameShared.Content;
using GameShared.World;
using Xunit;

namespace Starforge.Tests;

public sealed class SectorManagerTests
{
    private const string ShipYaml = """
        id: ship
        name: Тестовый корабль
        components:
          - type: transform
        """;

    private static EntityManager CreateEntityManager()
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml(ShipYaml);
        var factories = GameComponentFactories.CreateDefault();
        factories.ValidateAll(prototypes);
        return new EntityManager(new EntityFactory(prototypes, factories));
    }

    private static Entity CreateSectorShip(
        EntityManager entities,
        Vector3 localPosition,
        SectorCoordinates sector)
    {
        Entity ship = entities.Spawn("ship");
        ship.GetComponent<TransformComponent>().Position = localPosition;
        ship.SetComponent(new SectorComponent(sector));
        return ship;
    }

    [Fact]
    public void SectorManager_IndexesExplicitGalaxySectorsAndKeepsThemIsolated()
    {
        EntityManager entities = CreateEntityManager();
        Entity first = CreateSectorShip(
            entities, new Vector3(12f, 0f, 0f), new SectorCoordinates(0, 0, 0));
        Entity second = CreateSectorShip(
            entities, new Vector3(1024f, 0f, 0f), new SectorCoordinates(1, 0, 0));
        var sectors = new SectorManager();

        sectors.Register(first);
        sectors.Register(second);

        Assert.Equal(2, sectors.TrackedEntityCount);
        Assert.Equal(2, sectors.SectorCount);
        Assert.Contains(first.Id, sectors.GetEntityIds(new SectorCoordinates(0, 0, 0)));
        Assert.DoesNotContain(second.Id, sectors.GetEntityIds(new SectorCoordinates(0, 0, 0)));
        Assert.Contains(second.Id, sectors.GetEntityIds(new SectorCoordinates(1, 0, 0)));
    }

    [Fact]
    public void SectorManager_LocalMovementDoesNotChangeGalaxyMembership()
    {
        EntityManager entities = CreateEntityManager();
        var sector = new SectorCoordinates(-17, 240, 3);
        Entity ship = CreateSectorShip(entities, Vector3.Zero, sector);
        var sectors = new SectorManager();
        sectors.Register(ship);

        ship.GetComponent<TransformComponent>().Position = new Vector3(1_000_000_000f, -50_000_000f, 90_000_000f);
        sectors.Update(entities);

        Assert.True(sectors.TryGetSector(ship.Id, out SectorCoordinates current));
        Assert.Equal(sector, current);
        Assert.Equal(sector, ship.GetComponent<SectorComponent>().Coordinates);
        Assert.Contains(ship.Id, sectors.GetEntityIds(sector));
        Assert.Equal(1, sectors.SectorCount);
    }

    [Fact]
    public void SectorManager_DoesNotAutomaticallyRegisterUnassignedEntities()
    {
        EntityManager entities = CreateEntityManager();
        Entity ship = entities.Spawn("ship");
        ship.GetComponent<TransformComponent>().Position = new Vector3(2048f, -1f, 0f);
        var sectors = new SectorManager();

        sectors.Update(entities);

        Assert.False(ship.TryGetComponent<SectorComponent>(out _));
        Assert.False(sectors.TryGetSector(ship.Id, out _));
        Assert.Equal(0, sectors.TrackedEntityCount);
    }

    [Fact]
    public void SectorManager_ExplicitTravelChangesMembershipButPreservesLocalTransform()
    {
        EntityManager entities = CreateEntityManager();
        Vector3 localPosition = new(1234.5f, -87f, 456f);
        Entity ship = CreateSectorShip(
            entities, localPosition, new SectorCoordinates(0, 0, 0));
        var sectors = new SectorManager();
        sectors.Register(ship);
        var destination = new SectorCoordinates(1_000_000, -2_000_000, 99);

        bool moved = sectors.TryMoveToSector(ship, destination);

        Assert.True(moved);
        Assert.DoesNotContain(ship.Id, sectors.GetEntityIds(new SectorCoordinates(0, 0, 0)));
        Assert.Contains(ship.Id, sectors.GetEntityIds(destination));
        Assert.True(sectors.TryGetSector(ship.Id, out SectorCoordinates current));
        Assert.Equal(destination, current);
        Assert.Equal(destination, ship.GetComponent<SectorComponent>().Coordinates);
        Assert.Equal(localPosition, ship.GetComponent<TransformComponent>().Position);
    }

    [Fact]
    public void SectorManager_RejectsTravelForUnregisteredEntity()
    {
        EntityManager entities = CreateEntityManager();
        Entity ship = entities.Spawn("ship");
        var sectors = new SectorManager();

        Assert.False(sectors.TryMoveToSector(ship, new SectorCoordinates(2, 0, 0)));
    }

    [Fact]
    public void SectorManager_RemovesEntitiesThatLeaveTheEntityWorld()
    {
        EntityManager entities = CreateEntityManager();
        Entity ship = CreateSectorShip(entities, Vector3.Zero, default);
        var sectors = new SectorManager();
        sectors.Register(ship);

        Assert.True(entities.Remove(ship.Id));
        sectors.Update(entities);

        Assert.False(sectors.TryGetSector(ship.Id, out _));
        Assert.Empty(sectors.GetEntityIds(default));
        Assert.Equal(0, sectors.TrackedEntityCount);
        Assert.Equal(0, sectors.SectorCount);
    }
}
