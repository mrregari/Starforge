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

    private static Entity CreateSectorShip(EntityManager entities, Vector3 position)
    {
        Entity ship = entities.Spawn("ship");
        ship.GetComponent<TransformComponent>().Position = position;
        ship.SetComponent(new SectorComponent());
        return ship;
    }

    [Fact]
    public void SectorCoordinates_UsesFloorForPositiveAndNegativePositions()
    {
        Assert.Equal(new SectorCoordinates(0, 0, 0),
            SectorCoordinates.FromWorldPosition(Vector3.Zero));
        Assert.Equal(new SectorCoordinates(1, 0, 0),
            SectorCoordinates.FromWorldPosition(new Vector3(1024f, 0f, 0f)));
        Assert.Equal(new SectorCoordinates(-1, 0, 0),
            SectorCoordinates.FromWorldPosition(new Vector3(-0.01f, 0f, 0f)));
        Assert.Equal(new SectorCoordinates(-2, 0, 0),
            SectorCoordinates.FromWorldPosition(new Vector3(-1024.01f, 0f, 0f)));
    }

    [Fact]
    public void SectorCoordinates_RejectsNonFiniteAndOutOfRangePositions()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SectorCoordinates.FromWorldPosition(new Vector3(float.NaN, 0f, 0f)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SectorCoordinates.FromWorldPosition(new Vector3(float.MaxValue, 0f, 0f)));
    }

    [Fact]
    public void SectorManager_IndexesEntitiesAndKeepsSectorsIsolated()
    {
        EntityManager entities = CreateEntityManager();
        Entity first = CreateSectorShip(entities, new Vector3(12f, 0f, 0f));
        Entity second = CreateSectorShip(entities, new Vector3(1024f, 0f, 0f));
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
    public void SectorManager_AutomaticallyAssignsSectorToNewTransformEntities()
    {
        EntityManager entities = CreateEntityManager();
        Entity ship = entities.Spawn("ship");
        ship.GetComponent<TransformComponent>().Position = new Vector3(2048f, -1f, 0f);
        var sectors = new SectorManager();

        sectors.Update(entities);

        Assert.True(ship.TryGetComponent<SectorComponent>(out SectorComponent? component));
        Assert.NotNull(component);
        Assert.Equal(new SectorCoordinates(2, -1, 0), component!.Coordinates);
        Assert.Contains(ship.Id, sectors.GetEntityIds(new SectorCoordinates(2, -1, 0)));
    }

    [Fact]
    public void SectorManager_MovesEntityWhenItCrossesSectorBoundary()
    {
        EntityManager entities = CreateEntityManager();
        Entity ship = CreateSectorShip(entities, new Vector3(1023f, 0f, 0f));
        var sectors = new SectorManager();
        sectors.Register(ship);

        ship.GetComponent<TransformComponent>().Position = new Vector3(1024f, 0f, 0f);
        sectors.Update(entities);

        Assert.False(sectors.GetEntityIds(new SectorCoordinates(0, 0, 0)).Contains(ship.Id));
        Assert.Contains(ship.Id, sectors.GetEntityIds(new SectorCoordinates(1, 0, 0)));
        Assert.True(sectors.TryGetSector(ship.Id, out SectorCoordinates current));
        Assert.Equal(new SectorCoordinates(1, 0, 0), current);
        Assert.Equal(current, ship.GetComponent<SectorComponent>().Coordinates);
    }

    [Fact]
    public void SectorManager_RemovesEntitiesThatLeaveTheEntityWorld()
    {
        EntityManager entities = CreateEntityManager();
        Entity ship = CreateSectorShip(entities, Vector3.Zero);
        var sectors = new SectorManager();
        sectors.Register(ship);

        Assert.True(entities.Remove(ship.Id));
        sectors.Update(entities);

        Assert.False(sectors.TryGetSector(ship.Id, out _));
        Assert.Empty(sectors.GetEntityIds(new SectorCoordinates(0, 0, 0)));
        Assert.Equal(0, sectors.TrackedEntityCount);
        Assert.Equal(0, sectors.SectorCount);
    }
}
