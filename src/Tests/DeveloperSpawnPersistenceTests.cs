using GameShared.Content;
using GameShared.World;
using Starforge.Server.Debugging;
using Starforge.Server.World;
using Xunit;

namespace Starforge.Tests;

public sealed class DeveloperSpawnPersistenceTests
{
    [Fact]
    public void SectorSnapshot_ExcludesDeveloperSpawnedEntitiesButKeepsNormalEntities()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);
        SectorRuntime home = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);

        var persistentEntity = home.Entities.Spawn("ship_scout");
        home.Sectors.Register(persistentEntity, home.Id);

        var developerEntity = home.Entities.Spawn("ship_scout");
        developerEntity.AddComponent(new DeveloperSpawnedEntityComponent());
        home.Sectors.Register(developerEntity, home.Id);

        var developerAsteroid = home.Entities.Spawn("asteroid_small");
        developerAsteroid.AddComponent(new DeveloperSpawnedEntityComponent());
        home.Sectors.Register(developerAsteroid, home.Id);

        SectorSnapshot snapshot = SectorSnapshotService.Capture(home);

        SectorEntitySnapshot saved = Assert.Single(snapshot.Entities);
        Assert.Equal(persistentEntity.Id, saved.Id);
        Assert.DoesNotContain(snapshot.Entities, entity => entity.Id == developerEntity.Id);
        Assert.DoesNotContain(snapshot.Entities, entity => entity.Id == developerAsteroid.Id);
    }
}
