using System.Text.Json;
using GameShared.World;
using Xunit;

namespace Starforge.Tests;

public sealed class GalaxyRegistryTests
{
    [Fact]
    public void SectorId_IsStableAndRoundTripsThroughNetworkJson()
    {
        var sectorId = new SectorId(new Guid("30000000-0000-4000-8000-000000000001"));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        string json = JsonSerializer.Serialize(sectorId, options);
        SectorId restored = JsonSerializer.Deserialize<SectorId>(json, options);

        Assert.Equal(sectorId, restored);
        Assert.True(restored.IsValid);
        Assert.False(default(SectorId).IsValid);
    }

    [Fact]
    public void GalaxyRegistry_RegistersAndResolvesSectorByIdAndMapCoordinates()
    {
        var registry = new GalaxyRegistry();
        var descriptor = new SectorDescriptor(
            new SectorId(Guid.NewGuid()),
            new SectorCoordinates(-12, 4, 90),
            SectorType.Nebula,
            Seed: 987654321,
            Name: "Туманность");

        Assert.True(registry.TryRegister(descriptor));
        Assert.Equal(1, registry.SectorCount);
        Assert.True(registry.Contains(descriptor.Id));
        Assert.True(registry.TryGet(descriptor.Id, out SectorDescriptor? byId));
        Assert.Equal(descriptor, byId);
        Assert.True(registry.TryGetByCoordinates(descriptor.Coordinates, out SectorDescriptor? byCoordinates));
        Assert.Equal(descriptor.Id, byCoordinates!.Id);
        Assert.Equal(descriptor.Seed, byCoordinates.Seed);
        Assert.Equal(descriptor.Type, byCoordinates.Type);
    }

    [Fact]
    public void GalaxyRegistry_RejectsDuplicateIdsAndDuplicateMapCoordinates()
    {
        var registry = new GalaxyRegistry();
        var id = new SectorId(Guid.NewGuid());
        var coordinates = new SectorCoordinates(2, -3, 5);
        var first = new SectorDescriptor(id, coordinates, SectorType.StarSystem, 1, "Первая");
        var duplicateId = new SectorDescriptor(id, new SectorCoordinates(3, -3, 5), SectorType.DeepSpace, 2, "Дубликат ID");
        var duplicateCoordinates = new SectorDescriptor(
            new SectorId(Guid.NewGuid()), coordinates, SectorType.DeepSpace, 3, "Дубликат координат");

        Assert.True(registry.TryRegister(first));
        Assert.False(registry.TryRegister(duplicateId));
        Assert.False(registry.TryRegister(duplicateCoordinates));
        Assert.Equal(1, registry.SectorCount);
        Assert.True(registry.TryGetByCoordinates(coordinates, out SectorDescriptor? resolved));
        Assert.Equal(id, resolved!.Id);
    }

    [Fact]
    public void GalaxyRegistry_RejectsInvalidDescriptors()
    {
        var registry = new GalaxyRegistry();

        Assert.False(registry.TryRegister(new SectorDescriptor(
            default, new SectorCoordinates(0, 0, 0), SectorType.StarSystem, 1, "Пустой ID")));
        Assert.False(registry.TryRegister(new SectorDescriptor(
            new SectorId(Guid.NewGuid()), new SectorCoordinates(1, 0, 0), (SectorType)999, 1, "Неизвестный тип")));
        Assert.False(registry.TryRegister(new SectorDescriptor(
            new SectorId(Guid.NewGuid()), new SectorCoordinates(2, 0, 0), SectorType.DeepSpace, 1, "  ")));
        Assert.Equal(0, registry.SectorCount);
    }

    [Fact]
    public void GalaxyRegistry_ConnectionsRequireTwoKnownDistinctSectorsAndAreUndirected()
    {
        var registry = new GalaxyRegistry();
        SectorId first = new(Guid.NewGuid());
        SectorId second = new(Guid.NewGuid());
        SectorId missing = new(Guid.NewGuid());
        Assert.True(registry.TryRegister(new SectorDescriptor(first, new SectorCoordinates(0, 0, 0), SectorType.StarSystem, 1, "A")));
        Assert.True(registry.TryRegister(new SectorDescriptor(second, new SectorCoordinates(1, 0, 0), SectorType.DeepSpace, 2, "B")));

        Assert.False(registry.TryConnect(first, missing, SectorConnectionType.Gate));
        Assert.False(registry.TryConnect(first, first, SectorConnectionType.Gate));
        Assert.False(registry.TryConnect(first, second, (SectorConnectionType)999));
        Assert.True(registry.TryConnect(first, second, SectorConnectionType.Gate));
        Assert.False(registry.TryConnect(second, first, SectorConnectionType.Gate));

        SectorConnection firstLink = Assert.Single(registry.GetConnections(first));
        SectorConnection secondLink = Assert.Single(registry.GetConnections(second));
        Assert.Equal(firstLink, secondLink);
        Assert.Equal(1, registry.ConnectionCount);
    }

    [Fact]
    public void GalaxyRegistry_DevelopmentMapUsesStableKnownSectorIds()
    {
        GalaxyRegistry first = GalaxyRegistry.CreateDevelopmentRegistry();
        GalaxyRegistry second = GalaxyRegistry.CreateDevelopmentRegistry();

        Assert.Equal(7, first.SectorCount);
        Assert.True(first.TryGet(GalaxyRegistry.HomeSectorId, out SectorDescriptor? home));
        Assert.Equal(new SectorCoordinates(0, 0, 0), home!.Coordinates);
        Assert.True(first.TryGet(GalaxyRegistry.PositiveXSectorId, out SectorDescriptor? positiveX));
        Assert.Equal(new SectorCoordinates(1, 0, 0), positiveX!.Coordinates);
        Assert.True(second.TryGet(GalaxyRegistry.HomeSectorId, out SectorDescriptor? sameHome));
        Assert.Equal(home, sameHome);
    }
}
