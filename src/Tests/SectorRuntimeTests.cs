using System.Numerics;
using System.Security.Cryptography;
using Engine.Entities;
using Engine.Structures;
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
        Assert.Empty(runtimes.ActiveRuntimes.ToArray());
        Assert.False(home.IsActive);
        Assert.Empty(home.Entities.All);

        SectorRuntime destination = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
        Assert.NotSame(home, destination);
        Assert.NotSame(home.Entities, destination.Entities);
        Assert.NotSame(home.Systems, destination.Systems);
        Assert.NotSame(home.DynamicShipCollision, destination.DynamicShipCollision);
        Assert.Equal(2, runtimes.LoadedRuntimeCount);

        runtimes.AttachPlayer(home);
        runtimes.AttachPlayer(home);
        Assert.True(home.IsActive);
        Assert.Equal(2, home.ConnectedPlayerCount);
        Assert.Equal(1, runtimes.ActiveRuntimeCount);
        Assert.Equal(new[] { home }, runtimes.ActiveRuntimes.ToArray());

        runtimes.MovePlayer(home, destination);
        Assert.Equal(1, home.ConnectedPlayerCount);
        Assert.Equal(1, destination.ConnectedPlayerCount);
        Assert.Equal(2, runtimes.ActiveRuntimeCount);
        SectorRuntime[] activeAfterMove = runtimes.ActiveRuntimes.ToArray();
        Assert.Equal(2, activeAfterMove.Length);
        Assert.Contains(home, activeAfterMove);
        Assert.Contains(destination, activeAfterMove);

        runtimes.DetachPlayer(home);
        runtimes.DetachPlayer(destination);
        Assert.False(home.IsActive);
        Assert.False(destination.IsActive);
        Assert.Equal(0, runtimes.ActiveRuntimeCount);
        Assert.Empty(runtimes.ActiveRuntimes.ToArray());
        Assert.Equal(2, runtimes.LoadedRuntimeCount);
    }

    [Fact]
    public async Task SectorRuntimeManager_RestoresSavedSectorAndUnloadsOnlyAfterItBecomesInactive()
    {
        string directory = Path.Combine(Path.GetTempPath(), "starforge-runtime-tests", Guid.NewGuid().ToString("N"));
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);
        try
        {
            GameContent content = ContentLoader.Load();
            GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
            using var store = new FileSectorSnapshotStore(directory, key);

            var sourceManager = new SectorRuntimeManager(galaxy, content, store);
            SectorRuntime source = sourceManager.GetOrCreate(GalaxyRegistry.HomeSectorId);
            Entity ship = source.Entities.Spawn("ship_scout");
            ship.SetComponent(new SectorComponent(source.Id));
            source.Sectors.Register(ship, source.Id);
            await store.SaveAsync(SectorSnapshotService.Capture(source));

            var restoredManager = new SectorRuntimeManager(galaxy, content, store);
            SectorRuntime restored = restoredManager.GetOrCreate(GalaxyRegistry.HomeSectorId);
            Entity restoredShip = Assert.Single(restored.Entities.All);
            Assert.Equal(ship.Id, restoredShip.Id);
            Assert.Equal(GalaxyRegistry.HomeSectorId,
                restoredShip.GetComponent<SectorComponent>().Id);

            restoredManager.AttachPlayer(restored);
            Assert.Equal(0, restoredManager.UnloadInactive([restored.Id]));
            Assert.Same(restored, restoredManager.GetOrCreate(restored.Id));

            restoredManager.DetachPlayer(restored);
            Assert.Equal(1, restoredManager.UnloadInactive([restored.Id]));
            Assert.Equal(0, restoredManager.LoadedRuntimeCount);

            SectorRuntime loadedAgain = restoredManager.GetOrCreate(GalaxyRegistry.HomeSectorId);
            Assert.Equal(ship.Id, Assert.Single(loadedAgain.Entities.All).Id);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SectorRuntimeManager_CoalescesAsyncLoadsUntilCandidateRegistration()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);

        Task<SectorRuntime> firstLoad = runtimes.LoadSectorCandidateAsync(GalaxyRegistry.PositiveXSectorId);
        Task<SectorRuntime> secondLoad = runtimes.LoadSectorCandidateAsync(GalaxyRegistry.PositiveXSectorId);
        SectorRuntime[] candidates = await Task.WhenAll(firstLoad, secondLoad);

        Assert.Same(candidates[0], candidates[1]);
        Assert.Equal(0, runtimes.LoadedRuntimeCount);

        SectorRuntime registered = runtimes.RegisterLoadedCandidate(candidates[0]);
        Assert.Same(candidates[0], registered);
        Assert.Same(registered, runtimes.RegisterLoadedCandidate(candidates[1]));
        Assert.Equal(1, runtimes.LoadedRuntimeCount);
        Assert.Same(registered, await runtimes.GetOrCreateAsync(GalaxyRegistry.PositiveXSectorId));
    }

    [Fact]
    public void SectorRuntimeManager_GeneratesDeterministicAsteroidFieldsOutsideHomeSector()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var firstManager = new SectorRuntimeManager(galaxy, content);

        SectorRuntime home = firstManager.GetOrCreate(GalaxyRegistry.HomeSectorId);
        Assert.Empty(home.Entities.Query<DynamicColliderComponent>());
        Assert.Equal(0, SectorContentSpawnService.InitializeDefaultContent(home));

        SectorRuntime firstSector = firstManager.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
        Entity[] firstAsteroids = firstSector.Entities.Query<DynamicColliderComponent>()
            .OrderBy(entity => entity.Name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(SectorContentSpawnService.MaximumAsteroidsPerSector, firstAsteroids.Length);
        Assert.Equal(0, SectorContentSpawnService.InitializeDefaultContent(firstSector));
        Assert.All(firstAsteroids, asteroid =>
        {
            Assert.Equal("asteroid_small", asteroid.PrototypeId);
            Assert.Equal(firstSector.Id, asteroid.GetComponent<SectorComponent>().Id);
            Assert.Equal(AsteroidComponent.DefaultResourceId, asteroid.GetComponent<AsteroidComponent>().ResourceId);
            Assert.Equal(AsteroidComponent.DefaultMaximumReserve, asteroid.GetComponent<AsteroidComponent>().RemainingReserve);
            Assert.Contains(asteroid.Id, firstSector.Sectors.GetEntityIds(firstSector.Id));
            Assert.True(asteroid.GetComponent<DynamicColliderComponent>().Colliders.Count > 0);
            Assert.True(float.IsFinite(asteroid.GetComponent<TransformComponent>().Position.Length()));
        });

        for (int i = 0; i < firstAsteroids.Length; i++)
        for (int j = i + 1; j < firstAsteroids.Length; j++)
        {
            float distance = Vector3.Distance(
                firstAsteroids[i].GetComponent<TransformComponent>().Position,
                firstAsteroids[j].GetComponent<TransformComponent>().Position);
            Assert.True(distance >= 24f, $"Астероиды {i} и {j} слишком близко: {distance}.");
        }

        var secondManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime sameSeedSector = secondManager.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
        Vector3[] firstPositions = firstAsteroids
            .Select(entity => entity.GetComponent<TransformComponent>().Position)
            .ToArray();
        Vector3[] secondPositions = sameSeedSector.Entities.Query<DynamicColliderComponent>()
            .OrderBy(entity => entity.Name, StringComparer.Ordinal)
            .Select(entity => entity.GetComponent<TransformComponent>().Position)
            .ToArray();
        Assert.Equal(firstPositions, secondPositions);

        SectorRuntime differentSector = secondManager.GetOrCreate(GalaxyRegistry.NegativeXSectorId);
        Vector3[] differentPositions = differentSector.Entities.Query<DynamicColliderComponent>()
            .OrderBy(entity => entity.Name, StringComparer.Ordinal)
            .Select(entity => entity.GetComponent<TransformComponent>().Position)
            .ToArray();
        Assert.NotEqual(firstPositions[0], differentPositions[0]);
    }

    [Fact]
    public void MiningOutpostService_CreatesOneStationWhenExplicitlyRequested()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);

        SectorRuntime home = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
        Assert.Empty(home.Entities.Query<StationStorageComponent>());

        SectorRuntime miningSector = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
        Assert.Empty(miningSector.Entities.Query<StationStorageComponent>());
        Assert.True(MiningOutpostService.EnsureInitialized(miningSector));
        Entity station = Assert.Single(miningSector.Entities.Query<StationStorageComponent>());
        Assert.Equal("station_mining_outpost", station.PrototypeId);
        Assert.Equal(miningSector.Id, station.GetComponent<SectorComponent>().Id);
        Assert.Contains(station.Id, miningSector.Sectors.GetEntityIds(miningSector.Id));
        Assert.Equal(StationStorageComponent.DefaultCapacity,
            station.GetComponent<StationStorageComponent>().Capacity);
        Assert.False(MiningOutpostService.EnsureInitialized(miningSector));
        Assert.Single(miningSector.Entities.Query<StationStorageComponent>());
    }

    [Fact]
    public void SectorContentSpawnService_RequiresExplicitHomeOutpostAndPreventsDuplicates()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);

        SectorRuntime home = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
        Assert.Empty(home.Entities.Query<StationStorageComponent>());
        Assert.False(SectorContentSpawnService.EnsureMiningOutpost(home));
        Assert.True(SectorContentSpawnService.EnsureHomeOutpost(home));
        Assert.False(SectorContentSpawnService.EnsureHomeOutpost(home));

        Entity station = Assert.Single(home.Entities.Query<StationStorageComponent>());
        Assert.Equal("station_mining_outpost", station.PrototypeId);
        Assert.Equal(home.Id, station.GetComponent<SectorComponent>().Id);
        Assert.Equal(StationStorageComponent.DefaultCapacity,
            station.GetComponent<StationStorageComponent>().Capacity);

        SectorRuntime miningSector = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
        Assert.Throws<ArgumentException>(() => SectorContentSpawnService.EnsureHomeOutpost(miningSector));
        Assert.Empty(miningSector.Entities.Query<StationStorageComponent>());

        // Corrupt/pre-existing over-limit state is rejected rather than silently kept.
        SectorEntityLifecycleService.Spawn(home, "station_mining_outpost");
        Assert.Throws<InvalidDataException>(() => SectorContentSpawnService.EnsureHomeOutpost(home));
    }

    [Fact]
    public void SectorEntityLifecycle_SpawnRegistersAtomicallyAndCleansUpFailedConfiguration()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);
        SectorRuntime home = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
        int entityCountBefore = home.Entities.Count;
        int trackedCountBefore = home.Sectors.TrackedEntityCount;

        Entity asteroid = SectorEntityLifecycleService.Spawn(
            home,
            "asteroid_small",
            entity => entity.SetComponent(new AsteroidComponent()));

        Assert.True(home.Entities.TryGet(asteroid.Id, out Entity? registered));
        Assert.Same(asteroid, registered);
        Assert.True(home.Sectors.TryGetSector(asteroid.Id, out SectorId sector));
        Assert.Equal(home.Id, sector);
        Assert.Equal(home.Id, asteroid.GetComponent<SectorComponent>().Id);
        Assert.Equal(entityCountBefore + 1, home.Entities.Count);
        Assert.Equal(trackedCountBefore + 1, home.Sectors.TrackedEntityCount);

        Assert.Throws<InvalidOperationException>(() =>
            SectorEntityLifecycleService.Spawn(
                home,
                "asteroid_small",
                _ => throw new InvalidOperationException("test configuration failure")));

        Assert.Equal(entityCountBefore + 1, home.Entities.Count);
        Assert.Equal(trackedCountBefore + 1, home.Sectors.TrackedEntityCount);
        _ = Assert.Single(home.Entities.Query<AsteroidComponent>());
    }

    [Fact]
    public void SectorEntityLifecycle_DespawnAndTransferKeepEcsAndSectorIndexesConsistent()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);
        SectorRuntime home = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
        SectorRuntime destination = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);

        Entity disposable = SectorEntityLifecycleService.Spawn(home, "asteroid_small");
        long disposableId = disposable.Id;
        Assert.True(SectorEntityLifecycleService.Despawn(home, disposableId));
        Assert.False(home.Entities.TryGet(disposableId, out _));
        Assert.False(home.Sectors.TryGetSector(disposableId, out _));
        Assert.False(SectorEntityLifecycleService.Despawn(home, disposableId));

        Entity invalid = SectorEntityLifecycleService.Spawn(home, "asteroid_small");
        long invalidId = invalid.Id;
        Assert.True(invalid.RemoveComponent<TransformComponent>());
        Assert.False(SectorEntityLifecycleService.TryTransfer(home, destination, invalidId));
        Assert.True(home.Entities.TryGet(invalidId, out Entity? stillHome));
        Assert.Same(invalid, stillHome);
        Assert.True(home.Sectors.TryGetSector(invalidId, out SectorId invalidSector));
        Assert.Equal(home.Id, invalidSector);
        Assert.True(SectorEntityLifecycleService.Despawn(home, invalidId));

        Entity ship = home.Entities.Spawn("ship_scout");
        long shipId = ship.Id;

        // Не допускаем перенос ECS-сущности, которая не принадлежит секторному interest set.
        Assert.False(SectorEntityLifecycleService.TryTransfer(home, destination, shipId));
        Assert.True(home.Entities.TryGet(shipId, out Entity? unregistered));
        Assert.Same(ship, unregistered);
        Assert.False(destination.Entities.TryGet(shipId, out _));

        SectorEntityLifecycleService.RegisterExisting(home, ship);
        Guid persistentEntityId = ship.GetComponent<PersistentEntityIdComponent>().Value;
        Assert.NotEqual(Guid.Empty, persistentEntityId);
        ship.GetComponent<TransformComponent>().Position = new Vector3(12f, -3f, 7f);

        Assert.True(SectorEntityLifecycleService.TryTransfer(home, destination, shipId));
        Assert.False(home.Entities.TryGet(shipId, out _));
        Assert.False(home.Sectors.TryGetSector(shipId, out _));
        Assert.True(destination.Entities.TryGet(shipId, out Entity? moved));
        Assert.Same(ship, moved);
        Assert.True(destination.Sectors.TryGetSector(shipId, out SectorId sector));
        Assert.Equal(destination.Id, sector);
        Assert.Equal(destination.Id, moved!.GetComponent<SectorComponent>().Id);
        Assert.Equal(persistentEntityId, moved.GetComponent<PersistentEntityIdComponent>().Value);
        Assert.Equal(new Vector3(12f, -3f, 7f), moved.GetComponent<TransformComponent>().Position);

        Assert.False(SectorEntityLifecycleService.TryTransfer(home, destination, shipId));
        Assert.True(SectorEntityLifecycleService.Despawn(destination, shipId));
        Assert.False(destination.Entities.TryGet(shipId, out _));
        Assert.False(destination.Sectors.TryGetSector(shipId, out _));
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

    [Fact]
    public async Task SectorRuntimeManager_DoesNotRegenerateDespawnedAsteroidsAfterRestart()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            "starforge-asteroid-lifecycle-tests",
            Guid.NewGuid().ToString("N"));
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);

        try
        {
            GameContent content = ContentLoader.Load();
            GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
            Entity[] originalAsteroids;

            using (var firstStore = new FileSectorSnapshotStore(directory, key))
            {
                var firstManager = new SectorRuntimeManager(galaxy, content, firstStore);
                SectorRuntime runtime = firstManager.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
                originalAsteroids = runtime.Entities.Query<AsteroidComponent>()
                    .OrderBy(entity => entity.Id)
                    .ToArray();

                Assert.Equal(AsteroidFieldService.AsteroidsPerSector, originalAsteroids.Length);
                long depletedAsteroidId = originalAsteroids[0].Id;

                Assert.True(SectorEntityLifecycleService.Despawn(runtime, depletedAsteroidId));
                Assert.False(runtime.Entities.TryGet(depletedAsteroidId, out _));
                Assert.False(runtime.Sectors.TryGetSector(depletedAsteroidId, out _));

                SectorSnapshot snapshot = SectorSnapshotService.Capture(runtime);
                Assert.Equal(SectorSnapshotService.CurrentVersion, snapshot.Version);
                Assert.Equal(
                    AsteroidFieldService.AsteroidsPerSector - 1,
                    snapshot.Entities.Count(entity => entity.Asteroid is not null));

                await firstManager.SaveSnapshotsAsync([snapshot]);
                Assert.Equal(1, firstManager.UnloadInactive([runtime.Id]));
                Assert.Equal(0, firstManager.LoadedRuntimeCount);
            }

            // Новый snapshot-store и новый runtime manager имитируют повторный запуск сервера.
            using var restartedStore = new FileSectorSnapshotStore(directory, key);
            CryptographicOperations.ZeroMemory(key);
            var restartedManager = new SectorRuntimeManager(galaxy, content, restartedStore);
            SectorRuntime restored = restartedManager.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
            Entity[] restoredAsteroids = restored.Entities.Query<AsteroidComponent>()
                .OrderBy(entity => entity.Id)
                .ToArray();

            Assert.Equal(AsteroidFieldService.AsteroidsPerSector - 1, restoredAsteroids.Length);
            Assert.DoesNotContain(restoredAsteroids, entity => entity.Id == originalAsteroids[0].Id);
            Assert.Equal(
                originalAsteroids.Skip(1).Select(entity => entity.Id),
                restoredAsteroids.Select(entity => entity.Id));
            Assert.All(restoredAsteroids, entity =>
            {
                Assert.Equal(restored.Id, entity.GetComponent<SectorComponent>().Id);
                Assert.Contains(entity.Id, restored.Sectors.GetEntityIds(restored.Id));
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SectorAutosaveCoordinator_SavesSnapshotsBeforeUnloadingInactiveRuntimes()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            "starforge-sector-autosave-tests",
            Guid.NewGuid().ToString("N"));
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);

        try
        {
            GameContent content = ContentLoader.Load();
            GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();

            using var store = new FileSectorSnapshotStore(directory, key);
            CryptographicOperations.ZeroMemory(key);

            var runtimes = new SectorRuntimeManager(galaxy, content, store);
            SectorRuntime home = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
            SectorRuntime mining = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
            Assert.False(mining.IsActive);
            runtimes.AttachPlayer(home);

            var coordinator = new SectorAutosaveCoordinator(runtimes, new object());
            SectorAutosaveResult result = await coordinator.SaveAndUnloadInactiveAsync();

            Assert.Equal(2, result.SavedSectorCount);
            Assert.Equal(1, result.UnloadedRuntimeCount);
            Assert.Equal(1, runtimes.LoadedRuntimeCount);
            Assert.True(home.IsActive);
            Assert.Same(home, AssertRuntime(runtimes, GalaxyRegistry.HomeSectorId));
            Assert.False(runtimes.TryGet(GalaxyRegistry.PositiveXSectorId, out _));

            SectorSnapshot? savedMiningSector = await store.LoadAsync(GalaxyRegistry.PositiveXSectorId);
            Assert.NotNull(savedMiningSector);
            Assert.Equal(
                AsteroidFieldService.AsteroidsPerSector,
                savedMiningSector.Entities.Count(entity => entity.Asteroid is not null));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SectorAutosaveCoordinator_DoesNotUnloadAnyRuntimeWhenPersistenceFails()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);
        SectorRuntime home = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
        SectorRuntime mining = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);

        var coordinator = new SectorAutosaveCoordinator(runtimes, new object());

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => coordinator.SaveAndUnloadInactiveAsync());

        Assert.Equal(2, runtimes.LoadedRuntimeCount);
        Assert.Same(home, AssertRuntime(runtimes, GalaxyRegistry.HomeSectorId));
        Assert.Same(mining, AssertRuntime(runtimes, GalaxyRegistry.PositiveXSectorId));
    }

    private static SectorRuntime AssertRuntime(SectorRuntimeManager manager, SectorId sectorId)
    {
        Assert.True(manager.TryGet(sectorId, out SectorRuntime? runtime));
        return runtime ?? throw new InvalidOperationException($"Sector runtime {sectorId} was not loaded.");
    }


    [Fact]
    public void OwnedShipReconciliationService_PrefersNewerSectorSnapshotAndDespawnsStaleDuplicate()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);
        SectorRuntime olderRuntime = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
        SectorRuntime newerRuntime = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
        Guid ownerId = Guid.NewGuid();
        Guid shipId = Guid.NewGuid();

        Entity stale = SpawnOwnedShip(olderRuntime, content, shipId, ownerId);
        Entity current = SpawnOwnedShip(newerRuntime, content, shipId, ownerId);
        olderRuntime.LastSavedAtUtc = new DateTimeOffset(2026, 12, 25, 14, 0, 0, TimeSpan.Zero);
        newerRuntime.LastSavedAtUtc = new DateTimeOffset(2026, 12, 25, 14, 1, 0, TimeSpan.Zero);

        OwnedShipLocation? result =
            OwnedShipReconciliationService.FindOwnedShip(runtimes, ownerId);

        Assert.True(result.HasValue);
        Assert.Same(current, result.Value.Entity);
        Assert.False(olderRuntime.Entities.TryGet(stale.Id, out _));
        Assert.False(olderRuntime.Sectors.TryGetSector(stale.Id, out _));
        Assert.True(newerRuntime.Entities.TryGet(current.Id, out Entity? registered));
        Assert.Same(current, registered);
    }

    [Fact]
    public void OwnedShipReconciliationService_RejectsEqualTimestampDuplicateSnapshots()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);
        SectorRuntime first = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
        SectorRuntime second = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
        Guid ownerId = Guid.NewGuid();
        Guid shipId = Guid.NewGuid();
        DateTimeOffset sameTimestamp = new(2026, 12, 25, 14, 0, 0, TimeSpan.Zero);

        SpawnOwnedShip(first, content, shipId, ownerId);
        SpawnOwnedShip(second, content, shipId, ownerId);
        first.LastSavedAtUtc = sameTimestamp;
        second.LastSavedAtUtc = sameTimestamp;

        Assert.Throws<InvalidDataException>(() =>
            OwnedShipReconciliationService.FindOwnedShip(runtimes, ownerId));
    }

    [Fact]
    public void OwnedShipReconciliationService_RejectsShipIdAssignedToDifferentOwners()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);
        SectorRuntime first = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
        SectorRuntime second = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
        Guid shipId = Guid.NewGuid();

        SpawnOwnedShip(first, content, shipId, Guid.NewGuid());
        SpawnOwnedShip(second, content, shipId, Guid.NewGuid());
        first.LastSavedAtUtc = new DateTimeOffset(2026, 12, 25, 14, 0, 0, TimeSpan.Zero);
        second.LastSavedAtUtc = new DateTimeOffset(2026, 12, 25, 14, 1, 0, TimeSpan.Zero);

        Assert.Throws<InvalidDataException>(() =>
            OwnedShipReconciliationService.FindOwnedShip(runtimes, Guid.NewGuid()));
    }

    [Fact]
    public void OwnedShipReconciliationService_RejectsMultipleDifferentShipsForOneOwner()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);
        SectorRuntime first = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
        SectorRuntime second = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
        Guid ownerId = Guid.NewGuid();

        SpawnOwnedShip(first, content, Guid.NewGuid(), ownerId);
        SpawnOwnedShip(second, content, Guid.NewGuid(), ownerId);

        Assert.Throws<InvalidDataException>(() =>
            OwnedShipReconciliationService.FindOwnedShip(runtimes, ownerId));
    }

    [Fact]
    public void OwnedShipReconciliationService_RemovesDestroyedOwnedShipAndReturnsNoActiveShip()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);
        SectorRuntime home = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
        Guid ownerId = Guid.NewGuid();
        Entity destroyed = SpawnOwnedShip(home, content, Guid.NewGuid(), ownerId, destroyed: true);

        OwnedShipLocation? result =
            OwnedShipReconciliationService.FindOwnedShip(runtimes, ownerId);

        Assert.False(result.HasValue);
        Assert.False(home.Entities.TryGet(destroyed.Id, out _));
        Assert.False(home.Sectors.TryGetSector(destroyed.Id, out _));
    }

    private static Entity SpawnOwnedShip(
        SectorRuntime runtime,
        GameContent content,
        Guid shipId,
        Guid ownerId,
        bool destroyed = false)
    {
        var structure = new BlockStructure("Owned ship", 21, 13, 31, content.Blocks);
        if (destroyed)
        {
            Vector3 coreCenter = structure.CellToLocal(
                structure.Core.X,
                structure.Core.Y,
                structure.Core.Z);
            DamageOutcome outcome = structure.DamageBlockFromRayScalar(
                coreCenter + Vector3.UnitZ * 10f,
                -Vector3.UnitZ,
                reach: 20f,
                amount: float.MaxValue,
                out _);
            if (outcome != DamageOutcome.Destroyed)
                throw new InvalidOperationException("Test fixture failed to destroy its ship core.");
        }

        return SectorEntityLifecycleService.Spawn(runtime, "ship_scout", entity =>
        {
            entity.SetComponent(new ShipStructureComponent(structure));
            entity.SetComponent(new ShipOwnershipComponent(shipId, ownerId));
        });
    }


    [Fact]
    public async Task ClientDisconnectPersistenceService_CapturesAndPersistsBuilderAndSectorWithoutDeletingShip()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            "starforge-client-disconnect-tests",
            Guid.NewGuid().ToString("N"));
        byte[] sectorKey = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);
        byte[] builderKey = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);

        try
        {
            GameContent content = ContentLoader.Load();
            GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
            string sectorDirectory = Path.Combine(directory, "sectors");
            string builderDirectory = Path.Combine(directory, "builders");

            using var sectorStore = new FileSectorSnapshotStore(sectorDirectory, sectorKey);
            using var builderStore = new FileBuilderRoomStore(builderDirectory, builderKey);
            CryptographicOperations.ZeroMemory(sectorKey);
            CryptographicOperations.ZeroMemory(builderKey);

            var runtimes = new SectorRuntimeManager(galaxy, content, sectorStore);
            SectorRuntime home = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
            Guid playerId = Guid.NewGuid();
            Guid shipId = Guid.NewGuid();
            var shipStructure = new BlockStructure("Disconnect ship", 21, 13, 31, content.Blocks);

            Entity ship = SectorEntityLifecycleService.Spawn(home, "ship_scout", entity =>
            {
                entity.SetComponent(new ShipStructureComponent(shipStructure));
                entity.SetComponent(new ShipOwnershipComponent(shipId, playerId));
                entity.GetComponent<ShipControlComponent>().SetInput(
                    new ShipControlState(0.75f, -0.25f, 0.5f, 0.1f, Strafe: 0.35f));
            });
            runtimes.AttachPlayer(home);

            var builderWorld = new BlockStructure("Private Builder", 9, 9, 9, content.Blocks);
            var simulationLock = new object();
            ClientDisconnectPersistenceSnapshots captured;
            lock (simulationLock)
            {
                captured = ClientDisconnectPersistenceService.CaptureUnderSimulationLock(
                    playerId,
                    ship.Id,
                    builderWorld,
                    content.Hash,
                    home,
                    builderStore,
                    runtimes);
            }

            Assert.NotNull(captured.BuilderRoom);
            Assert.NotNull(captured.Sector);
            Assert.Equal(playerId, captured.BuilderRoom!.PlayerId);
            Assert.Equal(0, home.ConnectedPlayerCount);
            Assert.False(home.IsActive);
            Assert.Equal(ShipControlState.Neutral, ship.GetComponent<ShipControlComponent>().Input);
            Assert.True(home.Entities.TryGet(ship.Id, out Entity? stillPresent));
            Assert.Same(ship, stillPresent);
            Assert.True(home.Sectors.TryGetSector(ship.Id, out SectorId savedSectorId));
            Assert.Equal(home.Id, savedSectorId);

            ClientDisconnectPersistenceResult persisted =
                await ClientDisconnectPersistenceService.PersistAsync(
                    captured,
                    builderStore,
                    runtimes);

            Assert.True(persisted.BuilderSaved);
            Assert.True(persisted.SectorSaved);
            BuilderRoomSnapshot? loadedBuilder = await builderStore.LoadAsync(playerId);
            SectorSnapshot? loadedSector = await sectorStore.LoadAsync(home.Id);
            Assert.NotNull(loadedBuilder);
            Assert.NotNull(loadedSector);
            Assert.Equal(playerId, loadedBuilder.PlayerId);

            SectorEntitySnapshot persistedShip = Assert.Single(
                loadedSector.Entities,
                entity => entity.Id == ship.Id);
            Assert.Equal(shipId, persistedShip.ShipId);
            Assert.Equal(playerId, persistedShip.OwnerPlayerId);
            Assert.Equal(new ShipControlSnapshot(0f, 0f, 0f, 0f), persistedShip.Control);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sectorKey);
            CryptographicOperations.ZeroMemory(builderKey);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }


}
