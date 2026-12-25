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
    private static readonly SectorId Home = new(new Guid("20000000-0000-4000-8000-000000000001"));
    private static readonly SectorId Other = new(new Guid("20000000-0000-4000-8000-000000000002"));
    private static readonly SectorId Distant = new(new Guid("20000000-0000-4000-8000-000000000003"));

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

    private static Entity CreateSectorShip(EntityManager entities, Vector3 localPosition, SectorId sectorId)
    {
        Entity ship = entities.Spawn("ship");
        ship.GetComponent<TransformComponent>().Position = localPosition;
        ship.SetComponent(new SectorComponent(sectorId));
        return ship;
    }

    [Fact]
    public void SectorManager_IndexesByStableSectorIds()
    {
        EntityManager entities = CreateEntityManager();
        Entity first = CreateSectorShip(entities, new Vector3(12f, 0f, 0f), Home);
        Entity second = CreateSectorShip(entities, new Vector3(1024f, 0f, 0f), Other);
        var sectors = new SectorManager();

        sectors.Register(first, Home);
        sectors.Register(second, Other);

        Assert.Equal(2, sectors.TrackedEntityCount);
        Assert.Equal(2, sectors.SectorCount);
        Assert.Contains(first.Id, sectors.GetEntityIds(Home));
        Assert.DoesNotContain(second.Id, sectors.GetEntityIds(Home));
        Assert.Contains(second.Id, sectors.GetEntityIds(Other));
        Assert.Equal(Home, first.GetComponent<SectorComponent>().Id);
        Assert.Equal(Other, second.GetComponent<SectorComponent>().Id);
    }

    [Fact]
    public void SectorManager_LocalMovementDoesNotChangeGalaxyMembership()
    {
        EntityManager entities = CreateEntityManager();
        Entity ship = CreateSectorShip(entities, Vector3.Zero, Home);
        var sectors = new SectorManager();
        sectors.Register(ship, Home);

        ship.GetComponent<TransformComponent>().Position =
            new Vector3(1_000_000_000f, -50_000_000f, 90_000_000f);
        sectors.Update(entities);

        Assert.True(sectors.TryGetSector(ship.Id, out SectorId current));
        Assert.Equal(Home, current);
        Assert.Equal(Home, ship.GetComponent<SectorComponent>().Id);
        Assert.Contains(ship.Id, sectors.GetEntityIds(Home));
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
        Assert.False(ship.TryGetComponent<PersistentEntityIdComponent>(out _));
        Assert.False(sectors.TryGetSector(ship.Id, out _));
        Assert.Equal(0, sectors.TrackedEntityCount);
    }

    [Fact]
    public void SectorManager_TravelChangesSectorIdButPreservesLocalTransform()
    {
        EntityManager entities = CreateEntityManager();
        Vector3 localPosition = new(1234.5f, -87f, 456f);
        Entity ship = CreateSectorShip(entities, localPosition, Home);
        var sectors = new SectorManager();
        sectors.Register(ship, Home);
        Guid persistentId = ship.GetComponent<PersistentEntityIdComponent>().Value;
        Assert.NotEqual(Guid.Empty, persistentId);

        bool moved = sectors.TryMoveToSector(ship, Distant);

        Assert.True(moved);
        Assert.Equal(persistentId, ship.GetComponent<PersistentEntityIdComponent>().Value);
        Assert.DoesNotContain(ship.Id, sectors.GetEntityIds(Home));
        Assert.Contains(ship.Id, sectors.GetEntityIds(Distant));
        Assert.True(sectors.TryGetSector(ship.Id, out SectorId current));
        Assert.Equal(Distant, current);
        Assert.Equal(Distant, ship.GetComponent<SectorComponent>().Id);
        Assert.Equal(localPosition, ship.GetComponent<TransformComponent>().Position);
    }

    [Fact]
    public void SectorManager_RejectsInvalidTargetAndUnregisteredEntity()
    {
        EntityManager entities = CreateEntityManager();
        Entity ship = entities.Spawn("ship");
        var sectors = new SectorManager();

        Assert.False(sectors.TryMoveToSector(ship, Home));
        Entity registered = CreateSectorShip(entities, Vector3.Zero, Home);
        sectors.Register(registered, Home);
        Assert.False(sectors.TryMoveToSector(registered, default));
    }

    [Fact]
    public void SectorManager_RejectsDuplicatePersistentIdsWithinARuntime()
    {
        EntityManager entities = CreateEntityManager();
        Entity first = CreateSectorShip(entities, Vector3.Zero, Home);
        Entity duplicate = CreateSectorShip(entities, Vector3.One, Home);
        var sectors = new SectorManager();

        sectors.Register(first, Home);
        Guid persistentId = first.GetComponent<PersistentEntityIdComponent>().Value;
        duplicate.SetComponent(new PersistentEntityIdComponent(persistentId));

        Assert.Throws<InvalidOperationException>(() => sectors.Register(duplicate, Home));
        Assert.True(sectors.TryGetSector(first.Id, out SectorId firstSector));
        Assert.Equal(Home, firstSector);
        Assert.False(sectors.TryGetSector(duplicate.Id, out _));
        Assert.Equal(1, sectors.TrackedEntityCount);
    }

    [Fact]
    public void SectorManager_RemovesEntitiesThatLeaveTheEntityWorld()
    {
        EntityManager entities = CreateEntityManager();
        Entity ship = CreateSectorShip(entities, Vector3.Zero, Home);
        var sectors = new SectorManager();
        sectors.Register(ship, Home);

        Assert.True(entities.Remove(ship.Id));
        sectors.Update(entities);

        Assert.False(sectors.TryGetSector(ship.Id, out _));
        Assert.Empty(sectors.GetEntityIds(Home));
        Assert.Equal(0, sectors.TrackedEntityCount);
        Assert.Equal(0, sectors.SectorCount);
    }
}
