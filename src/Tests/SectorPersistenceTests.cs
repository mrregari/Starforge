using System.Numerics;
using Engine.Entities;
using GameShared.Components;
using GameShared.Content;
using GameShared.World;
using Starforge.Server.World;
using Xunit;

namespace Starforge.Tests;

public sealed class SectorPersistenceTests
{
    [Fact]
    public async Task SnapshotStore_RoundTripsAndRestoresSectorEntities()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var sourceManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime source = sourceManager.GetOrCreate(GalaxyRegistry.HomeSectorId);

        Entity ship = source.Entities.Spawn("ship_scout");
        var expectedPosition = new Vector3(12.5f, -4f, 90f);
        var expectedVelocity = new Vector3(3f, 0.5f, -2f);
        ship.GetComponent<TransformComponent>().Position = expectedPosition;
        ship.SetComponent(new PhysicsComponent(18f, expectedVelocity, new Vector3(0.1f, 0.2f, 0.3f)));
        ship.GetComponent<ShipControlComponent>().SetInput(new ShipControlState(0.75f, -0.25f, 0.5f, 0.1f));
        ship.SetComponent(new SectorComponent(source.Id));
        source.Sectors.Register(ship, source.Id);

        SectorSnapshot captured = SectorSnapshotService.Capture(source);
        string directory = Path.Combine(Path.GetTempPath(), "starforge-sector-tests", Guid.NewGuid().ToString("N"));
        var store = new FileSectorSnapshotStore(directory);

        try
        {
            await store.SaveAsync(captured);
            SectorSnapshot? loaded = await store.LoadAsync(source.Id);
            Assert.NotNull(loaded);
            Assert.Equal(captured.SectorId, loaded.SectorId);
            Assert.Equal(captured.Entities.Length, loaded.Entities.Length);

            var destinationManager = new SectorRuntimeManager(galaxy, content);
            SectorRuntime destination = destinationManager.GetOrCreate(GalaxyRegistry.HomeSectorId);
            SectorSnapshotService.Restore(loaded, destination, content);

            Entity restored = Assert.Single(destination.Entities.All);
            Assert.Equal(ship.Id, restored.Id);
            Assert.Equal(ship.PrototypeId, restored.PrototypeId);
            Assert.Equal(expectedPosition, restored.GetComponent<TransformComponent>().Position);
            Assert.Equal(expectedVelocity, restored.GetComponent<PhysicsComponent>().LinearVelocity);
            Assert.Equal(source.Id, restored.GetComponent<SectorComponent>().Id);
            Assert.Equal(new ShipControlState(0.75f, -0.25f, 0.5f, 0.1f), restored.GetComponent<ShipControlComponent>().Input);
            Assert.Contains(restored.Id, destination.Sectors.GetEntityIds(destination.Id));

            Assert.True(await store.DeleteAsync(source.Id));
            Assert.Null(await store.LoadAsync(source.Id));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Capture_RejectsComponentsWithoutPersistenceCodec()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var manager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime runtime = manager.GetOrCreate(GalaxyRegistry.HomeSectorId);
        Entity ship = runtime.Entities.Spawn("ship_scout");
        ship.AddComponent(new UnsupportedTestComponent());

        Assert.Throws<NotSupportedException>(() => SectorSnapshotService.Capture(runtime));
    }

    [Fact]
    public void Validate_RejectsDuplicateEntityIdsAndUnknownVersions()
    {
        SectorSnapshot valid = new(
            SectorSnapshotService.CurrentVersion,
            GalaxyRegistry.HomeSectorId,
            new SectorCoordinates(0, 0, 0),
            SectorType.StarSystem,
            1001,
            "Home",
            "test-content-hash",
            DateTimeOffset.UtcNow,
            []);

        Assert.Throws<InvalidDataException>(() =>
            SectorSnapshotService.Validate(valid with { Version = SectorSnapshotService.CurrentVersion + 1 }));

        var duplicate = new SectorEntitySnapshot(1, "ship_scout", "Scout", null, null, null);
        Assert.Throws<InvalidDataException>(() =>
            SectorSnapshotService.Validate(valid with { Entities = [duplicate, duplicate] }));
    }

    private sealed class UnsupportedTestComponent : IComponent { }
}
