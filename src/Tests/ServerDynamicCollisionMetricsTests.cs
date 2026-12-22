using System.Numerics;
using Engine.Entities;
using GameShared.Components;
using GameShared.Content;
using GameShared.Systems;
using Starforge.Server.Diagnostics;
using Xunit;

namespace Starforge.Tests;

public sealed class ServerDynamicCollisionMetricsTests
{
    [Fact]
    public void AddAggregatesPerSectorCollisionCounters()
    {
        GameContent content = ContentLoader.Load();

        EntityManager firstSector = content.CreateEntityManager();
        firstSector.Spawn("asteroid_small");
        var firstCollisionSystem = new DynamicShipCollisionSystem();
        firstCollisionSystem.Update(firstSector, 1f / 60f);

        EntityManager secondSector = content.CreateEntityManager();
        Entity firstAsteroid = secondSector.Spawn("asteroid_small");
        Entity secondAsteroid = secondSector.Spawn("asteroid_small");
        firstAsteroid.GetComponent<TransformComponent>().Position = new Vector3(100f, 0f, 0f);
        secondAsteroid.GetComponent<TransformComponent>().Position = new Vector3(200f, 0f, 0f);

        var secondCollisionSystem = new DynamicShipCollisionSystem();
        secondCollisionSystem.Update(secondSector, 1f / 60f);

        ServerDynamicCollisionMetrics combined = default(ServerDynamicCollisionMetrics)
            .Add(firstCollisionSystem)
            .Add(secondCollisionSystem);

        Assert.Equal(3, combined.BodyCount);
        Assert.Equal(2, combined.BroadphaseCandidateChecks);
        Assert.Equal(0, combined.BroadphasePairs);
        Assert.Equal(0, combined.NarrowphaseTests);
        Assert.Equal(0, combined.ResolvedContacts);
        Assert.Equal(0, combined.SweptContacts);
    }
}
