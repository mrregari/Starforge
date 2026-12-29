using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Engine.Entities;
using Engine.Parameters;
using Engine.Structures;
using Engine.World;
using GameShared.Components;
using GameShared.Content;
using GameShared.World;
using Starforge.Server.World;
using Starforge.Server.Debugging;
using Xunit;

namespace Starforge.Tests;

public sealed class SectorPersistenceTests
{
    [Fact]
    public async Task EncryptedSnapshotStore_RoundTripsSectorEntitiesWithoutWritingJson()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var sourceManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime source = sourceManager.GetOrCreate(GalaxyRegistry.HomeSectorId);

        Entity ship = source.Entities.Spawn("ship_scout");
        var shipStructure = new BlockStructure("Scout", 21, 13, 31, content.Blocks);
        Assert.True(shipStructure.PlaceBlockAt(shipStructure.Core.X + 1, shipStructure.Core.Y, shipStructure.Core.Z, "block_hull"));
        int hullX = shipStructure.Core.X + 1, hullY = shipStructure.Core.Y, hullZ = shipStructure.Core.Z;
        Assert.True(shipStructure.TrySubdivideBlockAt(hullX, hullY, hullZ, new Vector3(0.25f)));
        Assert.True(shipStructure.SetBlockParameter(hullX, hullY, hullZ, "owner", ParameterValue.Text("player")));
        Assert.True(shipStructure.SetBlockParameter(hullX, hullY, hullZ, "temperature", ParameterValue.Number(42.5)));

        Quaternion spatialRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f);
        var spatialGeometry = new BlockInstanceGeometry(
            new Vector3(2.5f, 0f, 0f),
            new BlockDimensions(new Vector3(1f, 2f, 0.25f)),
            spatialRotation);
        ushort spatialBlockId = content.Blocks.Get("block_hull").Id;
        Assert.True(shipStructure.TryPlaceSpatialBlocks(
            [new SpatialBlockPlacement(spatialBlockId, spatialGeometry, BlockShapeKind.BeveledBox)],
            out long[] spatialIds));
        long expectedSpatialId = Assert.Single(spatialIds);
        ship.SetComponent(new ShipStructureComponent(shipStructure));
        Guid expectedShipId = Guid.NewGuid();
        Guid expectedOwnerPlayerId = Guid.NewGuid();
        ship.SetComponent(new ShipOwnershipComponent(expectedShipId, expectedOwnerPlayerId));
        var expectedPosition = new Vector3(12.5f, -4f, 90f);
        var expectedVelocity = new Vector3(3f, 0.5f, -2f);
        ship.GetComponent<TransformComponent>().Position = expectedPosition;
        ship.SetComponent(new PhysicsComponent(18f, expectedVelocity, new Vector3(0.1f, 0.2f, 0.3f)));
        ship.GetComponent<ShipControlComponent>().SetInput(new ShipControlState(0.75f, -0.25f, 0.5f, 0.1f, Strafe: 0.35f));
        ship.SetComponent(new SectorComponent(source.Id));
        source.Sectors.Register(ship, source.Id);
        Guid expectedPersistentEntityId = ship.GetComponent<PersistentEntityIdComponent>().Value;

        SectorSnapshot captured = SectorSnapshotService.Capture(source);
        Guid capturedPersistentEntityId = Assert.Single(captured.Entities).PersistentEntityId
            ?? throw new InvalidDataException("Captured entity has no persistent ID.");
        Assert.NotEqual(Guid.Empty, expectedPersistentEntityId);
        Assert.Equal(expectedPersistentEntityId, capturedPersistentEntityId);
        Assert.Equal(SectorSnapshotService.CurrentVersion, captured.Version);
        SpatialBlockSnapshot capturedSpatial = Assert.Single(
            Assert.Single(captured.Entities).Structure!.SpatialBlocks!);
        Assert.Equal(expectedSpatialId, capturedSpatial.InstanceId);
        Assert.Equal("block_hull", capturedSpatial.PrototypeId);
        Assert.Equal(BlockShapeKind.BeveledBox, capturedSpatial.ShapeOverride);
        Assert.Equal(new Vector3Snapshot(1f, 2f, 0.25f), capturedSpatial.Size);

        // Зеркальный handedness — отдельное значение enum, оно должно пережить актуальный binary snapshot v12.
        SpatialBlockSnapshot mirroredSpatial = capturedSpatial with
        {
            Health = 1,
            ShapeOverride = BlockShapeKind.MirroredWedge
        };
        ShipStructureSnapshot mirroredStructure = Assert.Single(captured.Entities).Structure! with
        {
            SpatialBlocks = [mirroredSpatial]
        };
        SectorEntitySnapshot mirroredEntity = Assert.Single(captured.Entities) with
        {
            Structure = mirroredStructure
        };
        SectorSnapshot mirroredSnapshot = captured with { Entities = [mirroredEntity] };
        SectorSnapshotService.Validate(mirroredSnapshot);
        SectorSnapshot decodedMirror = SectorSnapshotBinaryCodec.Deserialize(
            SectorSnapshotBinaryCodec.Serialize(mirroredSnapshot));
        SpatialBlockSnapshot decodedMirroredSpatial = Assert.Single(
            Assert.Single(decodedMirror.Entities).Structure!.SpatialBlocks!);
        Assert.Equal(BlockShapeKind.MirroredWedge, decodedMirroredSpatial.ShapeOverride);
        Assert.Equal(SectorSnapshotService.CurrentVersion, decodedMirror.Version);
        string directory = CreateTemporaryDirectory();
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);
        using var store = new FileSectorSnapshotStore(directory, key);
        CryptographicOperations.ZeroMemory(key);

        try
        {
            await store.SaveAsync(captured);
            string filePath = GetSnapshotPath(directory, source.Id);
            byte[] encryptedBytes = await File.ReadAllBytesAsync(filePath);

            Assert.Equal("SFGSAVE1", Encoding.ASCII.GetString(encryptedBytes, 0, 8));
            Assert.NotEqual((byte)'{', encryptedBytes[0]);
            Assert.EndsWith(".sfsave", filePath);
            Assert.False(encryptedBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(captured.Name)) >= 0);

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(filePath));
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(directory));
            }

            SectorSnapshot? loaded = await store.LoadAsync(source.Id);
            Assert.NotNull(loaded);
            Assert.Equal(captured.SectorId, loaded.SectorId);
            Assert.Equal(captured.Entities.Length, loaded.Entities.Length);
            Assert.Equal(captured.ContentHash, loaded.ContentHash);
            Assert.Equal(expectedShipId, Assert.Single(loaded.Entities).ShipId);
            Assert.Equal(expectedOwnerPlayerId, Assert.Single(loaded.Entities).OwnerPlayerId);
            Assert.Equal(expectedPersistentEntityId,
                Assert.Single(loaded.Entities).PersistentEntityId
                    ?? throw new InvalidDataException("Loaded entity has no persistent ID."));
            SpatialBlockSnapshot loadedSpatial = Assert.Single(
                Assert.Single(loaded.Entities).Structure!.SpatialBlocks!);
            Assert.Equal(expectedSpatialId, loadedSpatial.InstanceId);
            Assert.Equal(capturedSpatial.Center, loadedSpatial.Center);
            Assert.Equal(capturedSpatial.Size, loadedSpatial.Size);
            Assert.Equal(capturedSpatial.Orientation, loadedSpatial.Orientation);
            Assert.Equal(BlockShapeKind.BeveledBox, loadedSpatial.ShapeOverride);

            var destinationManager = new SectorRuntimeManager(galaxy, content);
            SectorRuntime destination = destinationManager.GetOrCreate(GalaxyRegistry.HomeSectorId);
            SectorSnapshotService.Restore(loaded, destination, content);

            Entity restored = Assert.Single(destination.Entities.All);
            Assert.Equal(ship.Id, restored.Id);
            Assert.Equal(ship.PrototypeId, restored.PrototypeId);
            Assert.Equal(expectedPersistentEntityId, restored.GetComponent<PersistentEntityIdComponent>().Value);
            ShipOwnershipComponent restoredOwnership = restored.GetComponent<ShipOwnershipComponent>();
            Assert.Equal(expectedShipId, restoredOwnership.ShipId);
            Assert.Equal(expectedOwnerPlayerId, restoredOwnership.OwnerPlayerId);
            Assert.Equal(expectedPosition, restored.GetComponent<TransformComponent>().Position);
            Assert.Equal(expectedVelocity, restored.GetComponent<PhysicsComponent>().LinearVelocity);
            Assert.Equal(source.Id, restored.GetComponent<SectorComponent>().Id);
            Assert.Equal(
                new ShipControlState(0.75f, -0.25f, 0.5f, 0.1f, Strafe: 0.35f),
                restored.GetComponent<ShipControlComponent>().Input);
            var restoredStructure = restored.GetComponent<ShipStructureComponent>().Structure;
            Assert.Equal(21, restoredStructure.Grid.SizeX);
            SpatialBlock restoredShapeBlock = Assert.Single(
                restoredStructure.EnumerateSpatialBlocks(),
                block => block.InstanceId == expectedSpatialId);
            Assert.Equal(BlockShapeKind.BeveledBox, restoredShapeBlock.ShapeOverride);
            Assert.Equal(
                shipStructure.Grid.GetBlock(shipStructure.Core.X + 1, shipStructure.Core.Y, shipStructure.Core.Z),
                restoredStructure.Grid.GetBlock(restoredStructure.Core.X + 1, restoredStructure.Core.Y, restoredStructure.Core.Z));
            Assert.True(restoredStructure.TryGetAdaptiveBlock(hullX, hullY, hullZ, out AdaptiveVoxelBlock restoredAdaptive));
            Assert.True(shipStructure.TryGetAdaptiveBlock(hullX, hullY, hullZ, out AdaptiveVoxelBlock sourceAdaptive));
            Assert.Equal(sourceAdaptive.NodeCount, restoredAdaptive.NodeCount);
            Assert.Equal(sourceAdaptive.RemainingSubdivisionBudget, restoredAdaptive.RemainingSubdivisionBudget);
            Assert.True(restoredStructure.TryGetBlockParameters(hullX, hullY, hullZ, out var restoredParameters));
            Assert.Equal("player", restoredParameters.Get("owner").AsText());
            Assert.Equal(42.5, restoredParameters.Get("temperature").AsNumber());
            Assert.True(restoredStructure.TryGetSpatialBlock(expectedSpatialId, out SpatialBlock restoredSpatial));
            Assert.False(restoredStructure.IsLegacySpatialBlock(expectedSpatialId));
            Assert.Equal(spatialBlockId, restoredSpatial.Block.Id);
            Assert.Equal(new Vector3(2.5f, 0f, 0f), restoredSpatial.Geometry.Center);
            Assert.Equal(new Vector3(1f, 2f, 0.25f), restoredSpatial.Geometry.Dimensions.Value);
            Assert.InRange(MathF.Abs(Quaternion.Dot(spatialRotation, restoredSpatial.Geometry.Orientation)), 0.99999f, 1f);
            Assert.Equal(3, restoredStructure.SpatialBlockCount);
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
    public async Task SectorRuntimeManager_AdvancesTimestampForSameMillisecondSave()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        string directory = CreateTemporaryDirectory();
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);
        var store = new FileSectorSnapshotStore(directory, key);
        CryptographicOperations.ZeroMemory(key);

        try
        {
            var manager = new SectorRuntimeManager(galaxy, content, store);
            SectorRuntime runtime = manager.GetOrCreate(GalaxyRegistry.HomeSectorId);
            Entity ship = runtime.Entities.Spawn("ship_scout");
            ship.SetComponent(new SectorComponent(runtime.Id));
            runtime.Sectors.Register(ship, runtime.Id);

            SectorSnapshot first = SectorSnapshotService.Capture(runtime);
            await manager.SaveSnapshotsAsync([first]);

            var expectedPosition = new Vector3(25f, -7f, 13f);
            ship.GetComponent<TransformComponent>().Position = expectedPosition;
            SectorSnapshot second = SectorSnapshotService.Capture(runtime) with
            {
                SavedAtUtc = first.SavedAtUtc
            };

            await manager.SaveSnapshotsAsync([second]);

            SectorSnapshot? loaded = await store.LoadAsync(runtime.Id);
            Assert.NotNull(loaded);
            Assert.True(loaded.SavedAtUtc > first.SavedAtUtc);
            Assert.Equal(
                Vector3Snapshot.From(expectedPosition),
                Assert.Single(loaded.Entities).Transform!.Position);
            Assert.Equal(loaded.SavedAtUtc, runtime.LastSavedAtUtc);
        }
        finally
        {
            store.Dispose();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task EncryptedSnapshotStore_DoesNotOverwriteNewerSnapshotWithOlderState()
    {
        var (runtime, _, _) = CreateRuntimeWithShip();
        SectorSnapshot captured = SectorSnapshotService.Capture(runtime);
        DateTimeOffset serializedTime =
            DateTimeOffset.FromUnixTimeMilliseconds(captured.SavedAtUtc.ToUnixTimeMilliseconds());
        SectorSnapshot newer = captured with
        {
            SavedAtUtc = serializedTime.AddTicks(2),
            Name = "newer-sector"
        };
        SectorSnapshot older = captured with
        {
            SavedAtUtc = serializedTime.AddTicks(1),
            Name = "older-sector"
        };
        string directory = CreateTemporaryDirectory();
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);

        try
        {
            using (var firstProcessStore = new FileSectorSnapshotStore(directory, key))
                await firstProcessStore.SaveAsync(newer);

            // A new store instance simulates process restart: precision lost by the
            // binary timestamp must not allow an older same-millisecond snapshot to win.
            using (var restartedStore = new FileSectorSnapshotStore(directory, key))
            {
                await restartedStore.SaveAsync(older);
                SectorSnapshot? loaded = await restartedStore.LoadAsync(runtime.Id);
                Assert.NotNull(loaded);
                Assert.Equal("newer-sector", loaded.Name);
                Assert.Equal(serializedTime, loaded.SavedAtUtc);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task EncryptedSnapshotStore_RejectsWrongKey()
    {
        var (runtime, _, _) = CreateRuntimeWithShip();
        SectorSnapshot snapshot = SectorSnapshotService.Capture(runtime);
        string directory = CreateTemporaryDirectory();
        byte[] correctKey = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);
        byte[] wrongKey = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);

        try
        {
            using (var writer = new FileSectorSnapshotStore(directory, correctKey))
                await writer.SaveAsync(snapshot);

            using var reader = new FileSectorSnapshotStore(directory, wrongKey);
            await Assert.ThrowsAsync<InvalidDataException>(() => reader.LoadAsync(runtime.Id));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(correctKey);
            CryptographicOperations.ZeroMemory(wrongKey);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task EncryptedSnapshotStore_RejectsModifiedCiphertextOrTag()
    {
        var (runtime, _, _) = CreateRuntimeWithShip();
        SectorSnapshot snapshot = SectorSnapshotService.Capture(runtime);
        string directory = CreateTemporaryDirectory();
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);

        try
        {
            using var store = new FileSectorSnapshotStore(directory, key);
            await store.SaveAsync(snapshot);

            string filePath = GetSnapshotPath(directory, runtime.Id);
            byte[] file = await File.ReadAllBytesAsync(filePath);
            file[^1] ^= 0x80;
            await File.WriteAllBytesAsync(filePath, file);

            await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(runtime.Id));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task EncryptedSnapshotStore_AuthenticatesSectorIdInHeader()
    {
        var (runtime, _, _) = CreateRuntimeWithShip();
        SectorSnapshot snapshot = SectorSnapshotService.Capture(runtime);
        string directory = CreateTemporaryDirectory();
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);
        SectorId otherSectorId = GalaxyRegistry.PositiveXSectorId;

        try
        {
            using var store = new FileSectorSnapshotStore(directory, key);
            await store.SaveAsync(snapshot);

            File.Copy(
                GetSnapshotPath(directory, runtime.Id),
                GetSnapshotPath(directory, otherSectorId),
                overwrite: true);

            await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(otherSectorId));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task EncryptedSnapshotStore_AuthenticatesHeaderNonce()
    {
        var (runtime, _, _) = CreateRuntimeWithShip();
        SectorSnapshot snapshot = SectorSnapshotService.Capture(runtime);
        string directory = CreateTemporaryDirectory();
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);

        try
        {
            using var store = new FileSectorSnapshotStore(directory, key);
            await store.SaveAsync(snapshot);

            string filePath = GetSnapshotPath(directory, runtime.Id);
            byte[] file = await File.ReadAllBytesAsync(filePath);
            file[28] ^= 0x01; // nonce входит в аутентифицируемый заголовок
            await File.WriteAllBytesAsync(filePath, file);

            await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(runtime.Id));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task EncryptedSnapshotStore_RejectsUnknownEnvelopeVersion()
    {
        var (runtime, _, _) = CreateRuntimeWithShip();
        SectorSnapshot snapshot = SectorSnapshotService.Capture(runtime);
        string directory = CreateTemporaryDirectory();
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);

        try
        {
            using var store = new FileSectorSnapshotStore(directory, key);
            await store.SaveAsync(snapshot);

            string filePath = GetSnapshotPath(directory, runtime.Id);
            byte[] file = await File.ReadAllBytesAsync(filePath);
            file[8] = 0x7F;
            await File.WriteAllBytesAsync(filePath, file);

            await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(runtime.Id));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task EncryptedSnapshotStore_UsesFreshNonceForEveryWrite()
    {
        var (runtime, _, _) = CreateRuntimeWithShip();
        SectorSnapshot snapshot = SectorSnapshotService.Capture(runtime);
        string directory = CreateTemporaryDirectory();
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);

        try
        {
            using var store = new FileSectorSnapshotStore(directory, key);
            await store.SaveAsync(snapshot);
            byte[] first = await File.ReadAllBytesAsync(GetSnapshotPath(directory, runtime.Id));
            SectorSnapshot nextRevision = snapshot with { SavedAtUtc = snapshot.SavedAtUtc.AddMilliseconds(1) };
            await store.SaveAsync(nextRevision);
            byte[] second = await File.ReadAllBytesAsync(GetSnapshotPath(directory, runtime.Id));

            Assert.False(first.AsSpan(28, 12).SequenceEqual(second.AsSpan(28, 12)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void SectorSaveKey_RequiresAValidExternal32ByteBase64Secret()
    {
        Assert.Throws<InvalidOperationException>(() => SectorSaveKey.ParseBase64(null));
        Assert.Throws<InvalidOperationException>(() => SectorSaveKey.ParseBase64("not base64"));
        Assert.Throws<InvalidOperationException>(() =>
            SectorSaveKey.ParseBase64(Convert.ToBase64String(new byte[16])));

        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);
        try
        {
            byte[] parsed = SectorSaveKey.ParseBase64(Convert.ToBase64String(key));
            Assert.Equal(SectorSaveKey.KeySizeBytes, parsed.Length);
            CryptographicOperations.ZeroMemory(parsed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    [Fact]
    public void BinaryCodec_RejectsTrailingDataAndUnknownVersion()
    {
        var (runtime, _, _) = CreateRuntimeWithShip();
        SectorSnapshot snapshot = SectorSnapshotService.Capture(runtime);
        byte[] encoded = SectorSnapshotBinaryCodec.Serialize(snapshot);

        byte[] withTrailingData = [.. encoded, 0xAA];
        Assert.Throws<InvalidDataException>(() =>
            SectorSnapshotBinaryCodec.Deserialize(withTrailingData));
        Assert.Throws<InvalidDataException>(() =>
            SectorSnapshotBinaryCodec.Serialize(snapshot with
            {
                Version = SectorSnapshotService.CurrentVersion + 1
            }));
    }

    [Fact]
    public void Validate_RequiresUniquePersistentEntityIdsInVersionTwelve()
    {
        var (runtime, _, _) = CreateRuntimeWithShip();
        SectorSnapshot snapshot = SectorSnapshotService.Capture(runtime);
        SectorEntitySnapshot entity = Assert.Single(snapshot.Entities);

        Assert.Throws<InvalidDataException>(() =>
            SectorSnapshotService.Validate(snapshot with
            {
                Entities = [entity with { PersistentEntityId = null }]
            }));

        SectorEntitySnapshot duplicateIdentity = entity with
        {
            Id = entity.Id + 100,
            Name = $"{entity.Name} duplicate"
        };
        Assert.Throws<InvalidDataException>(() =>
            SectorSnapshotService.Validate(snapshot with
            {
                Entities = [entity, duplicateIdentity]
            }));
    }

    [Fact]
    public void LegacySectorSnapshots_MigratePersistentEntityIdsDeterministically()
    {
        var (source, content, galaxy) = CreateRuntimeWithShip();
        SectorSnapshot current = SectorSnapshotService.Capture(source);
        SectorSnapshot legacy = current with
        {
            Version = SectorSnapshotService.EleventhVersion,
            Entities = current.Entities
                .Select(entity => entity with { PersistentEntityId = null })
                .ToArray()
        };

        SectorSnapshot decodedLegacy = SectorSnapshotBinaryCodec.Deserialize(
            SectorSnapshotBinaryCodec.Serialize(legacy));
        Assert.Null(Assert.Single(decodedLegacy.Entities).PersistentEntityId);

        var firstManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime firstRuntime = firstManager.GetOrCreate(decodedLegacy.SectorId);
        SectorSnapshotService.Restore(decodedLegacy, firstRuntime, content);
        Entity firstRestored = Assert.Single(firstRuntime.Entities.All);
        Guid firstPersistentId = firstRestored.GetComponent<PersistentEntityIdComponent>().Value;

        var secondManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime secondRuntime = secondManager.GetOrCreate(decodedLegacy.SectorId);
        SectorSnapshotService.Restore(decodedLegacy, secondRuntime, content);
        Entity secondRestored = Assert.Single(secondRuntime.Entities.All);
        Guid secondPersistentId = secondRestored.GetComponent<PersistentEntityIdComponent>().Value;

        Assert.NotEqual(Guid.Empty, firstPersistentId);
        Assert.Equal(firstPersistentId, secondPersistentId);
        Assert.Equal(firstRestored.Id, secondRestored.Id);
        Assert.NotEqual(
            Assert.Single(current.Entities).PersistentEntityId
                ?? throw new InvalidDataException("Current entity has no persistent ID."),
            firstPersistentId);
    }

    [Fact]
    public void Capture_RejectsComponentsWithoutPersistenceCodec()
    {
        var (runtime, _, _) = CreateRuntimeWithShip();
        Entity ship = Assert.Single(runtime.Entities.All);
        ship.AddComponent(new UnsupportedTestComponent());

        Assert.Throws<NotSupportedException>(() => SectorSnapshotService.Capture(runtime));
    }

    [Fact]
    public void Restore_MigratesContentHashWhenAllStoredPrototypesRemainAvailable()
    {
        var (source, content, galaxy) = CreateRuntimeWithShip();
        SectorSnapshot snapshot = SectorSnapshotService.Capture(source) with { ContentHash = "previous-content-hash" };
        var updatedContent = new GameContent(
            content.Prototypes,
            content.Blocks,
            GameComponentFactories.CreateDefault(),
            "updated-content-hash");
        var destinationManager = new SectorRuntimeManager(galaxy, updatedContent);
        SectorRuntime destination = destinationManager.GetOrCreate(GalaxyRegistry.HomeSectorId);

        bool migrated = SectorSnapshotService.Restore(snapshot, destination, updatedContent);

        Assert.True(migrated);
        Entity restored = Assert.Single(destination.Entities.All);
        Assert.Equal(snapshot.Entities[0].Id, restored.Id);
        Assert.Equal(snapshot.Entities[0].PrototypeId, restored.PrototypeId);
    }

    [Fact]
    public void Restore_RejectsMissingPrototypeDuringContentMigrationBeforeCreatingEntities()
    {
        var (source, content, galaxy) = CreateRuntimeWithShip();
        SectorSnapshot snapshot = SectorSnapshotService.Capture(source);
        Entity secondShip = source.Entities.Spawn("ship_scout");
        SectorEntityLifecycleService.RegisterExisting(source, secondShip);
        snapshot = SectorSnapshotService.Capture(source) with
        {
            ContentHash = "previous-content-hash",
            Entities =
            [
                SectorSnapshotService.Capture(source).Entities[0],
                SectorSnapshotService.Capture(source).Entities[1] with { PrototypeId = "removed_ship_prototype" }
            ]
        };
        var updatedContent = new GameContent(
            content.Prototypes,
            content.Blocks,
            GameComponentFactories.CreateDefault(),
            "updated-content-hash");
        var destinationManager = new SectorRuntimeManager(galaxy, updatedContent);
        SectorRuntime destination = destinationManager.GetOrCreate(GalaxyRegistry.HomeSectorId);

        InvalidDataException exception = Assert.Throws<InvalidDataException>(() =>
            SectorSnapshotService.Restore(snapshot, destination, updatedContent));

        Assert.Contains("removed_ship_prototype", exception.Message, StringComparison.Ordinal);
        Assert.Empty(destination.Entities.All);
    }

    [Fact]
    public void Restore_StillRejectsSnapshotsFromDifferentSectorSeed()
    {
        var (source, content, galaxy) = CreateRuntimeWithShip();
        SectorSnapshot snapshot = SectorSnapshotService.Capture(source) with { Seed = 9999 };
        var destinationManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime destination = destinationManager.GetOrCreate(GalaxyRegistry.HomeSectorId);

        InvalidDataException exception = Assert.Throws<InvalidDataException>(() =>
            SectorSnapshotService.Restore(snapshot, destination, content));

        Assert.Contains("Seed:", exception.Message, StringComparison.Ordinal);
        Assert.Empty(destination.Entities.All);
    }

    [Fact]
    public void BinaryCodec_RestoresVersionOneSnapshotsWithNeutralStrafe()
    {
        var (runtime, _, _) = CreateRuntimeWithShip();
        Entity ship = Assert.Single(runtime.Entities.All);
        ship.GetComponent<ShipControlComponent>().SetInput(
            new ShipControlState(0.5f, 0f, 0f, 0f, Strafe: 1f));

        SectorSnapshot current = SectorSnapshotService.Capture(runtime);
        SectorSnapshot legacy = current with
        {
            Version = SectorSnapshotService.LegacyVersion,
            Entities = current.Entities.Select(entity => entity with { PersistentEntityId = null }).ToArray()
        };

        byte[] payload = SectorSnapshotBinaryCodec.Serialize(legacy);
        SectorSnapshot restored = SectorSnapshotBinaryCodec.Deserialize(payload);

        Assert.Equal(SectorSnapshotService.LegacyVersion, restored.Version);
        Assert.Equal(0f, Assert.Single(restored.Entities).Control!.Strafe);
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

        var duplicate = new SectorEntitySnapshot(
            1, "ship_scout", "Scout",
            new TransformSnapshot(default, new QuaternionSnapshot(0, 0, 0, 1), new Vector3Snapshot(1, 1, 1)),
            null, null,
            PersistentEntityId: Guid.NewGuid());
        Assert.Throws<InvalidDataException>(() =>
            SectorSnapshotService.Validate(valid with { Entities = [duplicate, duplicate] }));
    }

    [Fact]
    public void Restore_RejectsUnknownShipBlockBeforeCreatingEntities()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var sourceManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime source = sourceManager.GetOrCreate(GalaxyRegistry.HomeSectorId);
        Entity ship = source.Entities.Spawn("ship_scout");
        ship.SetComponent(new ShipStructureComponent(new BlockStructure("Scout", 21, 13, 31, content.Blocks)));
        source.Sectors.Register(ship, source.Id);

        SectorSnapshot captured = SectorSnapshotService.Capture(source);
        SectorEntitySnapshot entity = Assert.Single(captured.Entities);
        ShipStructureSnapshot structure = entity.Structure!;
        BlockCellSnapshot[] invalidBlocks = [.. structure.Blocks];
        invalidBlocks[0] = invalidBlocks[0] with { PrototypeId = "missing_block_prototype" };
        SectorSnapshot invalid = captured with
        {
            Entities = [entity with
            {
                Structure = structure with { Blocks = invalidBlocks }
            }]
        };

        var destinationManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime destination = destinationManager.GetOrCreate(GalaxyRegistry.HomeSectorId);
        Assert.Throws<InvalidDataException>(() => SectorSnapshotService.Restore(invalid, destination, content));
        Assert.Empty(destination.Entities.All);
    }

    [Fact]
    public void BinaryCodec_VersionThreeGridMigratesAndVersionFourUsesStablePrototypeIds()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var manager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime runtime = manager.GetOrCreate(GalaxyRegistry.HomeSectorId);
        Entity ship = runtime.Entities.Spawn("ship_scout");
        var structure = new BlockStructure("Scout", 21, 13, 31, content.Blocks);
        Assert.True(structure.PlaceBlockAt(structure.Core.X + 1, structure.Core.Y, structure.Core.Z, "block_hull"));
        ship.SetComponent(new ShipStructureComponent(structure));
        runtime.Sectors.Register(ship, runtime.Id);

        SectorSnapshot current = SectorSnapshotService.Capture(runtime);
        SectorEntitySnapshot currentEntity = Assert.Single(current.Entities);
        ShipStructureSnapshot currentStructure = currentEntity.Structure!;
        BlockCellSnapshot[] shuffledNumericIds = currentStructure.Blocks
            .Select(block => block with { BlockId = ushort.MaxValue }).ToArray();
        SectorSnapshot stableIdSnapshot = current with
        {
            Entities = [currentEntity with
            {
                Structure = currentStructure with { Blocks = shuffledNumericIds }
            }]
        };

        SectorSnapshot decodedV4 = SectorSnapshotBinaryCodec.Deserialize(
            SectorSnapshotBinaryCodec.Serialize(stableIdSnapshot));
        var stableDestinationManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime stableDestination = stableDestinationManager.GetOrCreate(GalaxyRegistry.HomeSectorId);
        SectorSnapshotService.Restore(decodedV4, stableDestination, content);
        Assert.Equal(2, Assert.Single(stableDestination.Entities.All)
            .GetComponent<ShipStructureComponent>().Structure.Stats.BlockCount);

        BlockCellSnapshot[] legacyBlocks = currentStructure.Blocks
            .Select(block => block with { PrototypeId = null, Adaptive = null, Parameters = null }).ToArray();
        SectorSnapshot legacyV3 = current with
        {
            Version = SectorSnapshotService.ThirdVersion,
            Entities = [currentEntity with
            {
                Structure = currentStructure with { Blocks = legacyBlocks },
                PersistentEntityId = null
            }]
        };
        SectorSnapshot decodedV3 = SectorSnapshotBinaryCodec.Deserialize(SectorSnapshotBinaryCodec.Serialize(legacyV3));
        var legacyDestinationManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime legacyDestination = legacyDestinationManager.GetOrCreate(GalaxyRegistry.HomeSectorId);
        SectorSnapshotService.Restore(decodedV3, legacyDestination, content);
        Assert.Equal(2, Assert.Single(legacyDestination.Entities.All)
            .GetComponent<ShipStructureComponent>().Structure.Stats.BlockCount);
    }

    [Fact]
    public void BinaryCodec_RestoresVersionFourWithoutSpatialSection()
    {
        var (runtime, content, _) = CreateRuntimeWithShip();
        Entity ship = Assert.Single(runtime.Entities.All);
        var structure = new BlockStructure("Legacy v4", 21, 13, 31, content.Blocks);
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X + 1, structure.Core.Y, structure.Core.Z, "block_hull"));
        ship.SetComponent(new ShipStructureComponent(structure));

        SectorSnapshot current = SectorSnapshotService.Capture(runtime);
        SectorEntitySnapshot entity = Assert.Single(current.Entities);
        ShipStructureSnapshot shipStructure = entity.Structure!;
        SectorSnapshot versionFour = current with
        {
            Version = SectorSnapshotService.FourthVersion,
            Entities = [entity with
            {
                Structure = shipStructure with { SpatialBlocks = null },
                PersistentEntityId = null
            }]
        };

        byte[] encoded = SectorSnapshotBinaryCodec.Serialize(versionFour);
        SectorSnapshot decoded = SectorSnapshotBinaryCodec.Deserialize(encoded);
        Assert.Equal(SectorSnapshotService.FourthVersion, decoded.Version);
        Assert.Null(Assert.Single(decoded.Entities).Structure!.SpatialBlocks);
        Assert.Contains(
            Assert.Single(decoded.Entities).Structure!.Blocks,
            block => block.PrototypeId == "block_hull");
    }

    [Fact]
    public void Snapshot_RestoresGridRegionsConnectedThroughAFreeformBridge()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var sourceManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime source = sourceManager.GetOrCreate(GalaxyRegistry.HomeSectorId);
        Entity ship = source.Entities.Spawn("ship_scout");
        var structure = new BlockStructure("Spatial bridge", 21, 13, 31, content.Blocks);
        BlockDefinition hull = content.Blocks.Get("block_hull");
        int leftX = structure.Core.X + 1;
        int rightX = structure.Core.X + 3;
        structure.Grid.SetBlock(leftX, structure.Core.Y, structure.Core.Z, new Block(hull.Id, hull.MaxHealth));
        structure.Grid.SetBlock(rightX, structure.Core.Y, structure.Core.Z, new Block(hull.Id, hull.MaxHealth));
        structure.Refresh();
        Assert.Equal(1, structure.Stats.DisconnectedCount);

        var bridgeGeometry = new BlockInstanceGeometry(
            new Vector3(2f, 0f, 0f),
            BlockDimensions.Unit,
            Quaternion.Identity);
        Assert.True(structure.TryPlaceSpatialBlocks(
            [new SpatialBlockPlacement(hull.Id, bridgeGeometry)],
            out long[] bridgeIds));
        Assert.Single(bridgeIds);
        Assert.Equal(0, structure.Stats.DisconnectedCount);

        ship.SetComponent(new ShipStructureComponent(structure));
        ship.SetComponent(new SectorComponent(source.Id));
        source.Sectors.Register(ship, source.Id);
        SectorSnapshot snapshot = SectorSnapshotService.Capture(source);

        var destinationManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime destination = destinationManager.GetOrCreate(GalaxyRegistry.HomeSectorId);
        SectorSnapshotService.Restore(snapshot, destination, content);

        BlockStructure restored = Assert.Single(destination.Entities.All)
            .GetComponent<ShipStructureComponent>().Structure;
        Assert.Equal(4, restored.SpatialBlockCount);
        Assert.Equal(0, restored.Stats.DisconnectedCount);
        Assert.True(restored.IsSpatialBlockConnected(bridgeIds[0]));
    }

    [Fact]
    public void Restore_RejectsDisconnectedSpatialBlockBeforeCreatingEntities()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var sourceManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime source = sourceManager.GetOrCreate(GalaxyRegistry.HomeSectorId);
        Entity ship = source.Entities.Spawn("ship_scout");
        var structure = new BlockStructure("Spatial source", 21, 13, 31, content.Blocks);
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X + 1, structure.Core.Y, structure.Core.Z, "block_hull"));
        ushort hullId = content.Blocks.Get("block_hull").Id;
        var geometry = new BlockInstanceGeometry(
            new Vector3(2f, 0f, 0f),
            BlockDimensions.Unit,
            Quaternion.Identity);
        Assert.True(structure.TryPlaceSpatialBlocks(
            [new SpatialBlockPlacement(hullId, geometry)], out _));
        ship.SetComponent(new ShipStructureComponent(structure));
        ship.SetComponent(new SectorComponent(source.Id));
        source.Sectors.Register(ship, source.Id);

        SectorSnapshot captured = SectorSnapshotService.Capture(source);
        SectorEntitySnapshot entitySnapshot = Assert.Single(captured.Entities);
        ShipStructureSnapshot savedStructure = entitySnapshot.Structure!;
        SpatialBlockSnapshot[] invalidSpatial = [.. savedStructure.SpatialBlocks!];
        invalidSpatial[0] = invalidSpatial[0] with
        {
            Center = new Vector3Snapshot(20f, 0f, 0f)
        };
        SectorSnapshot invalid = captured with
        {
            Entities = [entitySnapshot with
            {
                Structure = savedStructure with { SpatialBlocks = invalidSpatial }
            }]
        };

        var destinationManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime destination = destinationManager.GetOrCreate(GalaxyRegistry.HomeSectorId);
        Assert.Throws<InvalidDataException>(() =>
            SectorSnapshotService.Restore(invalid, destination, content));
        Assert.Empty(destination.Entities.All);
    }

    [Fact]
    public async Task SectorRuntimeManager_MigratesLegacySnapshotWithInitialAsteroidField()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var sourceManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime source = sourceManager.GetOrCreate(GalaxyRegistry.PositiveXSectorId);

        foreach (Entity asteroid in source.Entities.Query<DynamicColliderComponent>().ToArray())
        {
            Assert.True(source.Entities.Remove(asteroid.Id));
            source.Sectors.RemoveEntity(asteroid.Id);
        }

        Entity ship = source.Entities.Spawn("ship_scout");
        ship.SetComponent(new SectorComponent(source.Id));
        source.Sectors.Register(ship, source.Id);

        SectorSnapshot currentSnapshot = SectorSnapshotService.Capture(source);
        SectorSnapshot legacySnapshot = currentSnapshot with
        {
            Version = SectorSnapshotService.SixthVersion,
            Entities = currentSnapshot.Entities.Select(entity => entity with { PersistentEntityId = null }).ToArray()
        };
        Assert.Single(legacySnapshot.Entities);

        string directory = CreateTemporaryDirectory();
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);
        using var store = new FileSectorSnapshotStore(directory, key);
        CryptographicOperations.ZeroMemory(key);

        try
        {
            await store.SaveAsync(legacySnapshot);
            var restoredManager = new SectorRuntimeManager(galaxy, content, store);
            SectorRuntime restored = restoredManager.GetOrCreate(GalaxyRegistry.PositiveXSectorId);

            Assert.Equal(AsteroidFieldService.AsteroidsPerSector,
                restored.Entities.Query<DynamicColliderComponent>().Count());
            Assert.Contains(restored.Entities.All, entity => entity.PrototypeId == "ship_scout");
            Assert.All(restored.Entities.Query<DynamicColliderComponent>(), asteroid =>
                Assert.Equal(restored.Id, asteroid.GetComponent<SectorComponent>().Id));
        }
        finally
        {
            store.Dispose();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task AsteroidFieldSnapshot_RestoresCollidersAndPreservesAnEmptyDepletedField()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var sourceManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime source = sourceManager.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
        Entity[] sourceAsteroids = source.Entities.Query<DynamicColliderComponent>()
            .OrderBy(entity => entity.Name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(AsteroidFieldService.AsteroidsPerSector, sourceAsteroids.Length);

        SectorSnapshot initialSnapshot = SectorSnapshotService.Capture(source);
        SectorSnapshot decodedSnapshot = SectorSnapshotBinaryCodec.Deserialize(
            SectorSnapshotBinaryCodec.Serialize(initialSnapshot));
        Assert.Equal(AsteroidFieldService.AsteroidsPerSector, decodedSnapshot.Entities.Length);

        string directory = CreateTemporaryDirectory();
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);
        using var store = new FileSectorSnapshotStore(directory, key);
        CryptographicOperations.ZeroMemory(key);

        try
        {
            await store.SaveAsync(decodedSnapshot);
            var restoredManager = new SectorRuntimeManager(galaxy, content, store);
            SectorRuntime restored = restoredManager.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
            Entity[] restoredAsteroids = restored.Entities.Query<DynamicColliderComponent>()
                .OrderBy(entity => entity.Name, StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(AsteroidFieldService.AsteroidsPerSector, restoredAsteroids.Length);
            for (int i = 0; i < restoredAsteroids.Length; i++)
            {
                Assert.Equal(sourceAsteroids[i].Name, restoredAsteroids[i].Name);
                Assert.Equal(
                    sourceAsteroids[i].GetComponent<TransformComponent>().Position,
                    restoredAsteroids[i].GetComponent<TransformComponent>().Position);
                Assert.True(restoredAsteroids[i].GetComponent<DynamicColliderComponent>().Colliders.Count > 0);
                Assert.Contains(restoredAsteroids[i].Id, restored.Sectors.GetEntityIds(restored.Id));
            }

            foreach (Entity asteroid in restoredAsteroids)
            {
                Assert.True(restored.Entities.Remove(asteroid.Id));
                restored.Sectors.RemoveEntity(asteroid.Id);
            }

            SectorSnapshot depletedSnapshot = SectorSnapshotService.Capture(restored) with
            {
                SavedAtUtc = decodedSnapshot.SavedAtUtc.AddMilliseconds(1)
            };
            Assert.Empty(depletedSnapshot.Entities);
            await store.SaveAsync(depletedSnapshot);

            var depletedManager = new SectorRuntimeManager(galaxy, content, store);
            SectorRuntime depleted = depletedManager.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
            Assert.Empty(depleted.Entities.Query<DynamicColliderComponent>());
            Assert.Empty(depleted.Entities.All);
        }
        finally
        {
            store.Dispose();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void BinaryCodec_RoundTripsAdaptiveVoxelTreeAndTypedBlockParameters()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var manager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime runtime = manager.GetOrCreate(GalaxyRegistry.HomeSectorId);
        Entity ship = runtime.Entities.Spawn("ship_scout");
        var structure = new BlockStructure("Scout", 21, 13, 31, content.Blocks);
        Assert.True(structure.TryPlaceSpatialBlocks(
            [
                new SpatialBlockPlacement(
                    content.Blocks.Get("block_hull").Id,
                    new BlockInstanceGeometry(
                        new Vector3(0f, 1f, 0f),
                        new BlockDimensions(Vector3.One),
                        Quaternion.Identity))
            ],
            out long[] spatialIds));
        long spatialId = Assert.Single(spatialIds);
        Assert.True(structure.SetSpatialBlockParameter(
            spatialId, "shipWeapon.group.override", ParameterValue.Number(4)));

        int x = structure.Core.X, y = structure.Core.Y, z = structure.Core.Z;
        Assert.True(structure.TrySubdivideBlockAt(x, y, z, new Vector3(0.5f)));
        Assert.True(structure.TryGetAdaptiveBlock(x, y, z, out AdaptiveVoxelBlock sourceAdaptive));
        VoxelDamageResult damage = sourceAdaptive.ApplyDamage(new Vector3(0.1f), 1_000_000f);
        Assert.True(damage.LeavesDestroyed > 0);
        Assert.True(structure.SetBlockParameter(x, y, z, "module", ParameterValue.Text("reactor")));
        Assert.True(structure.SetBlockParameter(x, y, z, "enabled", ParameterValue.Boolean(true)));
        Assert.True(structure.SetBlockParameter(x, y, z, "offset", ParameterValue.Vector(new Vector3(1, 2, 3))));
        ship.SetComponent(new ShipStructureComponent(structure));
        runtime.Sectors.Register(ship, runtime.Id);

        SectorSnapshot snapshot = SectorSnapshotService.Capture(runtime);
        SectorSnapshot decoded = SectorSnapshotBinaryCodec.Deserialize(SectorSnapshotBinaryCodec.Serialize(snapshot));
        var destinationManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime destination = destinationManager.GetOrCreate(GalaxyRegistry.HomeSectorId);
        SectorSnapshotService.Restore(decoded, destination, content);

        BlockStructure restored = Assert.Single(destination.Entities.All)
            .GetComponent<ShipStructureComponent>().Structure;
        Assert.True(restored.TryGetAdaptiveBlock(x, y, z, out AdaptiveVoxelBlock adaptive));
        Assert.Equal(sourceAdaptive.NodeCount, adaptive.NodeCount);
        Assert.False(adaptive.ContainsMaterial(new Vector3(0.1f)));
        Assert.True(restored.TryGetBlockParameters(x, y, z, out var parameters));
        Assert.Equal("reactor", parameters.Get("module").AsText());
        Assert.True(parameters.Get("enabled").AsBoolean());
        Assert.Equal(new Vector3(1, 2, 3), parameters.Get("offset").AsVector());
        Assert.True(restored.TryGetSpatialBlockParameter(
            spatialId, "shipWeapon.group.override", out ParameterValue spatialGroup));
        Assert.Equal(4d, spatialGroup.AsNumber());
    }

    [Fact]
    public void Capture_SkipsDestroyedOwnedShipAndKeepsHealthySectorEntities()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var manager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime runtime = manager.GetOrCreate(GalaxyRegistry.HomeSectorId);

        Entity wreck = runtime.Entities.Spawn("ship_scout");
        var wreckStructure = new BlockStructure("Destroyed persistence test ship", 5, 5, 5, content.Blocks);
        wreck.SetComponent(new ShipStructureComponent(wreckStructure));
        wreck.SetComponent(new ShipOwnershipComponent(Guid.NewGuid(), Guid.NewGuid()));
        wreck.SetComponent(new SectorComponent(runtime.Id));
        runtime.Sectors.Register(wreck, runtime.Id);
        Vector3 wreckCoreCenter = wreckStructure.CellToLocal(
            wreckStructure.Core.X, wreckStructure.Core.Y, wreckStructure.Core.Z);
        Assert.Equal(
            DamageOutcome.Destroyed,
            wreckStructure.DamageBlockFromRayScalar(
                wreckCoreCenter - Vector3.UnitX * 2f, Vector3.UnitX, 4f, 1000f, out _));

        Entity healthy = runtime.Entities.Spawn("ship_scout");
        healthy.SetComponent(new ShipStructureComponent(StarterShipFactory.Create(content.Blocks)));
        healthy.SetComponent(new ShipOwnershipComponent(Guid.NewGuid(), Guid.NewGuid()));
        healthy.SetComponent(new SectorComponent(runtime.Id));
        runtime.Sectors.Register(healthy, runtime.Id);

        SectorSnapshot snapshot = SectorSnapshotService.Capture(runtime);

        SectorEntitySnapshot savedShip = Assert.Single(snapshot.Entities);
        Assert.Equal(healthy.Id, savedShip.Id);
        Assert.DoesNotContain(snapshot.Entities, entity => entity.Id == wreck.Id);
    }

    [Fact]
    public void SectorSnapshotV12_RoundTripsPersistentIdentityAndResourceStateAndMigratesOlderVersions()
    {
        (SectorRuntime source, GameContent content, GalaxyRegistry galaxy) = CreateRuntimeWithShip();
        Entity ship = Assert.Single(source.Entities.All);
        ship.SetComponent(new ShipStructureComponent(StarterShipFactory.Create(content.Blocks)));
        ship.SetComponent(new ShipOwnershipComponent(Guid.NewGuid(), Guid.NewGuid()));

        var cargo = new ShipCargoComponent(200);
        Assert.Equal(75, cargo.AddResource(AsteroidComponent.DefaultResourceId, 75));
        ship.SetComponent(cargo);

        Entity station = source.Entities.Spawn("station_mining_outpost");
        station.Name = "Mining Outpost";
        station.GetComponent<TransformComponent>().Position = new Vector3(120f, 0f, 0f);
        var stationStorage = new StationStorageComponent(1_000);
        Assert.Equal(125, stationStorage.AddResource(AsteroidComponent.DefaultResourceId, 125));
        station.SetComponent(stationStorage);
        station.SetComponent(new SectorComponent(source.Id));
        source.Sectors.Register(station, source.Id);

        Entity asteroid = source.Entities.Spawn("asteroid_small");
        asteroid.GetComponent<TransformComponent>().Position = new Vector3(100f, 0f, 0f);
        asteroid.SetComponent(new AsteroidComponent("iron_ore", 100, 37));
        asteroid.SetComponent(new SectorComponent(source.Id));
        source.Sectors.Register(asteroid, source.Id);

        SectorSnapshot captured = SectorSnapshotService.Capture(source);
        Assert.Equal(SectorSnapshotService.CurrentVersion, captured.Version);

        SectorSnapshot decoded = SectorSnapshotBinaryCodec.Deserialize(
            SectorSnapshotBinaryCodec.Serialize(captured));
        SectorEntitySnapshot asteroidState = Assert.Single(decoded.Entities, entity => entity.Id == asteroid.Id);
        Assert.Equal(new AsteroidSnapshot("iron_ore", 100, 37), asteroidState.Asteroid);
        SectorEntitySnapshot shipState = Assert.Single(decoded.Entities, entity => entity.Id == ship.Id);
        Assert.Equal(200, shipState.Cargo!.Capacity);
        Assert.Equal(75, Assert.Single(shipState.Cargo.Resources).Amount);
        SectorEntitySnapshot stationState = Assert.Single(decoded.Entities, entity => entity.Id == station.Id);
        Assert.Equal(1_000, stationState.StationStorage!.Capacity);
        Assert.Equal(125, Assert.Single(stationState.StationStorage.Resources).Amount);

        var destinationManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime destination = destinationManager.GetOrCreate(source.Id);
        SectorSnapshotService.Restore(decoded, destination, content);

        Entity restoredAsteroidEntity = Assert.Single(destination.Entities.Query<AsteroidComponent>());
        AsteroidComponent restoredAsteroid = restoredAsteroidEntity.GetComponent<AsteroidComponent>();
        Assert.Equal(37, restoredAsteroid.RemainingReserve);
        Entity restoredCargoEntity = Assert.Single(destination.Entities.Query<ShipCargoComponent>());
        ShipCargoComponent restoredCargo = restoredCargoEntity.GetComponent<ShipCargoComponent>();
        Assert.Equal(75, restoredCargo.Resources["iron_ore"]);
        Entity restoredStation = Assert.Single(destination.Entities.Query<StationStorageComponent>());
        StationStorageComponent restoredStorage = restoredStation.GetComponent<StationStorageComponent>();
        Assert.Equal(1_000, restoredStorage.Capacity);
        Assert.Equal(125, restoredStorage.Resources["iron_ore"]);

        // v10 уже сохраняла груз и астероиды, но ещё не знала о состоянии станционного хранилища.
        SectorSnapshot legacyV10 = captured with
        {
            Version = SectorSnapshotService.TenthVersion,
            Entities = captured.Entities
                .Select(entity => entity with { StationStorage = null, PersistentEntityId = null })
                .ToArray()
        };
        SectorSnapshot decodedV10 = SectorSnapshotBinaryCodec.Deserialize(
            SectorSnapshotBinaryCodec.Serialize(legacyV10));
        var v10Manager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime v10Destination = v10Manager.GetOrCreate(source.Id);
        SectorSnapshotService.Restore(decodedV10, v10Destination, content);
        StationStorageComponent defaultStorage = Assert.Single(v10Destination.Entities.Query<StationStorageComponent>())
            .GetComponent<StationStorageComponent>();
        Assert.Equal(StationStorageComponent.DefaultCapacity, defaultStorage.Capacity);
        Assert.Empty(defaultStorage.Resources);

        // Снимки v7 не содержали остаток руды/груз и станционное хранилище; прототип станции
        // восстанавливает только своё начальное пустое состояние.
        SectorSnapshot legacyV7 = captured with
        {
            Version = SectorSnapshotService.SeventhVersion,
            Entities = captured.Entities
                .Select(entity => entity with
                {
                    Asteroid = null,
                    Cargo = null,
                    StationStorage = null,
                    PersistentEntityId = null
                })
                .ToArray()
        };
        SectorSnapshot decodedV7 = SectorSnapshotBinaryCodec.Deserialize(
            SectorSnapshotBinaryCodec.Serialize(legacyV7));
        var legacyManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime legacyDestination = legacyManager.GetOrCreate(source.Id);
        SectorSnapshotService.Restore(decodedV7, legacyDestination, content);

        Entity migratedAsteroidEntity = Assert.Single(legacyDestination.Entities.Query<AsteroidComponent>());
        AsteroidComponent migratedAsteroid = migratedAsteroidEntity.GetComponent<AsteroidComponent>();
        Assert.Equal(AsteroidComponent.DefaultMaximumReserve, migratedAsteroid.RemainingReserve);
        Assert.Empty(legacyDestination.Entities.Query<ShipCargoComponent>());
    }

    [Fact]
    public void StationStorageComponent_EnforcesCapacityAndRejectsInvalidResourceIds()
    {
        var storage = new StationStorageComponent(3);

        Assert.Equal(2, storage.AddResource("iron_ore", 2));
        Assert.Equal(1, storage.AddResource("copper_ore", 2));
        Assert.Equal(3, storage.UsedCapacity);
        Assert.Equal(0, storage.FreeCapacity);
        Assert.Equal(0, storage.AddResource("ice", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => storage.AddResource("iron_ore", 0));
        Assert.Throws<ArgumentException>(() => storage.AddResource("invalid resource", 1));
    }

    private static (SectorRuntime Runtime, GameContent Content, GalaxyRegistry Galaxy) CreateRuntimeWithShip()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var manager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime runtime = manager.GetOrCreate(GalaxyRegistry.HomeSectorId);
        Entity ship = runtime.Entities.Spawn("ship_scout");
        ship.SetComponent(new SectorComponent(runtime.Id));
        runtime.Sectors.Register(ship, runtime.Id);
        return (runtime, content, galaxy);
    }

    private static string CreateTemporaryDirectory() =>
        Path.Combine(Path.GetTempPath(), "starforge-sector-tests", Guid.NewGuid().ToString("N"));

    private static string GetSnapshotPath(string directory, SectorId sectorId) =>
        Path.Combine(directory, $"sector-{sectorId.Value:N}.sfsave");

    [Engine.Entities.ComponentStatePolicyAttribute(
        Engine.Entities.ComponentStatePolicy.RuntimeState | Engine.Entities.ComponentStatePolicy.Persisted)]
    private sealed class UnsupportedTestComponent : IComponent { }
    [Fact]
    public void ComponentStatePolicies_AllProductionComponentsDeclareValidContracts()
    {
        ComponentStatePolicyContract.ValidateAssembly(typeof(Entity).Assembly);
        ComponentStatePolicyContract.ValidateAssembly(typeof(AsteroidComponent).Assembly);
        ComponentStatePolicyContract.ValidateAssembly(typeof(DeveloperSpawnedEntityComponent).Assembly);
    }

    [Fact]
    public void ComponentStatePolicies_DescribeCurrentPrototypeRuntimePersistenceAndReplicationBoundaries()
    {
        Assert.Equal(
            ComponentStatePolicy.PrototypeData
                | ComponentStatePolicy.RuntimeState
                | ComponentStatePolicy.Replicated
                | ComponentStatePolicy.Persisted,
            ComponentStatePolicyContract.GetRequiredPolicy<TransformComponent>());
        Assert.Equal(
            ComponentStatePolicy.PrototypeData,
            ComponentStatePolicyContract.GetRequiredPolicy<ShipBlockComponent>());
        Assert.Equal(
            ComponentStatePolicy.RuntimeState | ComponentStatePolicy.Persisted,
            ComponentStatePolicyContract.GetRequiredPolicy<AsteroidComponent>());
        Assert.Equal(
            ComponentStatePolicy.PrototypeData | ComponentStatePolicy.RuntimeState,
            ComponentStatePolicyContract.GetRequiredPolicy<DynamicColliderComponent>());
        Assert.Equal(
            ComponentStatePolicy.PrototypeData | ComponentStatePolicy.RuntimeState | ComponentStatePolicy.Persisted,
            ComponentStatePolicyContract.GetRequiredPolicy<ShipControlComponent>());
        Assert.Equal(
            ComponentStatePolicy.RuntimeState | ComponentStatePolicy.Replicated | ComponentStatePolicy.Persisted,
            ComponentStatePolicyContract.GetRequiredPolicy<ShipStructureComponent>());
        Assert.Equal(
            ComponentStatePolicy.RuntimeState | ComponentStatePolicy.Replicated | ComponentStatePolicy.Persisted,
            ComponentStatePolicyContract.GetRequiredPolicy<ShipCargoComponent>());
        Assert.Equal(
            ComponentStatePolicy.PrototypeData | ComponentStatePolicy.RuntimeState | ComponentStatePolicy.Replicated | ComponentStatePolicy.Persisted,
            ComponentStatePolicyContract.GetRequiredPolicy<StationStorageComponent>());
    }

    [Fact]
    public void ComponentStatePolicies_RejectMissingAndInvalidDeclarations()
    {
        Assert.Throws<InvalidOperationException>(
            () => ComponentStatePolicyContract.GetRequiredPolicy(typeof(UnclassifiedTestComponent)));
        Assert.Throws<InvalidOperationException>(
            () => ComponentStatePolicyContract.GetRequiredPolicy(typeof(ReplicatedWithoutRuntimeTestComponent)));
    }

    [Fact]
    public void SectorSnapshot_IgnoresDeclaredRuntimeOnlyComponentsButRejectsUnsupportedPersistedComponents()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);
        SectorRuntime home = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);

        Entity runtimeOnly = home.Entities.Spawn("ship_scout");
        runtimeOnly.AddComponent(new RuntimeOnlyTestComponent());
        home.Sectors.Register(runtimeOnly, home.Id);
        SectorSnapshot snapshot = SectorSnapshotService.Capture(home);
        Assert.Contains(snapshot.Entities, saved => saved.Id == runtimeOnly.Id);

        Entity unsupportedPersistent = home.Entities.Spawn("ship_scout");
        unsupportedPersistent.AddComponent(new UnsupportedPersistedTestComponent());
        home.Sectors.Register(unsupportedPersistent, home.Id);
        Assert.Throws<NotSupportedException>(() => SectorSnapshotService.Capture(home));
    }

    [Engine.Entities.ComponentStatePolicyAttribute(Engine.Entities.ComponentStatePolicy.RuntimeState)]
    private sealed class RuntimeOnlyTestComponent : IComponent { }

    [Engine.Entities.ComponentStatePolicyAttribute(
        Engine.Entities.ComponentStatePolicy.RuntimeState | Engine.Entities.ComponentStatePolicy.Persisted)]
    private sealed class UnsupportedPersistedTestComponent : IComponent { }

    private sealed class UnclassifiedTestComponent : IComponent { }

    [Engine.Entities.ComponentStatePolicyAttribute(Engine.Entities.ComponentStatePolicy.Replicated)]
    private sealed class ReplicatedWithoutRuntimeTestComponent : IComponent { }



    [Fact]
    public async Task FracturedAsteroidSnapshot_PreservesIntegrityOreCoreAndMissingCollider()
    {
        string directory = CreateTemporaryDirectory();
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);
        long expectedEntityId;
        int expectedOre;
        Vector3 expectedScale;

        try
        {
            GameContent content = ContentLoader.Load();
            GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();

            using (var store = new FileSectorSnapshotStore(directory, key))
            {
                var sourceManager = new SectorRuntimeManager(galaxy, content);
                SectorRuntime source = sourceManager.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
                Entity asteroid = source.Entities.Query<AsteroidComponent, DynamicColliderComponent>()
                    .OrderBy(entity => entity.Id)
                    .First();
                expectedEntityId = asteroid.Id;
                AsteroidComponent state = asteroid.GetComponent<AsteroidComponent>();
                expectedOre = state.RemainingReserve;
                Assert.True(state.ApplyImpactDamage(AsteroidComponent.DefaultMaximumIntegrity));
                Assert.True(state.IsFractured);
                Assert.True(asteroid.RemoveComponent<DynamicColliderComponent>());
                TransformComponent transform = asteroid.GetComponent<TransformComponent>();
                transform.Scale *= AsteroidComponent.FracturedScaleMultiplier;
                expectedScale = transform.Scale;

                SectorSnapshot snapshot = SectorSnapshotService.Capture(source);
                AsteroidSnapshot asteroidSnapshot = snapshot.Entities.Single(entity => entity.Id == asteroid.Id).Asteroid!;
                Assert.Equal(AsteroidComponent.DefaultMaximumIntegrity, asteroidSnapshot.MaximumIntegrity);
                Assert.Equal(0, asteroidSnapshot.RemainingIntegrity);

                SectorSnapshot decoded = SectorSnapshotBinaryCodec.Deserialize(
                    SectorSnapshotBinaryCodec.Serialize(snapshot));
                AsteroidSnapshot decodedAsteroid = decoded.Entities.Single(entity => entity.Id == asteroid.Id).Asteroid!;
                Assert.Equal(0, decodedAsteroid.RemainingIntegrity);

                // v13 did not store shell integrity; intact legacy asteroids migrate with full integrity.
                SectorSnapshot legacyV13 = snapshot with
                {
                    Version = SectorSnapshotService.ThirteenthVersion,
                    Entities = snapshot.Entities
                        .Select(entity => entity.Id == asteroid.Id
                            ? entity with
                            {
                                Asteroid = entity.Asteroid! with
                                {
                                    MaximumIntegrity = AsteroidComponent.DefaultMaximumIntegrity,
                                    RemainingIntegrity = AsteroidComponent.DefaultMaximumIntegrity
                                }
                            }
                            : entity)
                        .ToArray()
                };
                SectorSnapshot decodedLegacy = SectorSnapshotBinaryCodec.Deserialize(
                    SectorSnapshotBinaryCodec.Serialize(legacyV13));
                Assert.All(decodedLegacy.Entities.Where(entity => entity.Asteroid is not null),
                    entity => Assert.Equal(
                        AsteroidComponent.DefaultMaximumIntegrity,
                        entity.Asteroid!.RemainingIntegrity));

                await store.SaveAsync(decoded);
            }

            using var restoreStore = new FileSectorSnapshotStore(directory, key);
            var restoredManager = new SectorRuntimeManager(galaxy, content, restoreStore);
            SectorRuntime restored = restoredManager.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
            Entity restoredAsteroid = restored.Entities.All.Single(entity => entity.Id == expectedEntityId);
            AsteroidComponent restoredState = restoredAsteroid.GetComponent<AsteroidComponent>();

            Assert.True(restoredState.IsFractured);
            Assert.Equal(0, restoredState.RemainingIntegrity);
            Assert.Equal(expectedOre, restoredState.RemainingReserve);
            Assert.False(restoredAsteroid.HasComponent<DynamicColliderComponent>());
            Assert.Equal(expectedScale, restoredAsteroid.GetComponent<TransformComponent>().Scale);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

}
