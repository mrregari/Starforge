using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Engine.Entities;
using Engine.Structures;
using GameShared.Components;
using GameShared.Content;
using GameShared.World;
using Starforge.Server.World;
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
        ship.SetComponent(new ShipStructureComponent(shipStructure));
        var expectedPosition = new Vector3(12.5f, -4f, 90f);
        var expectedVelocity = new Vector3(3f, 0.5f, -2f);
        ship.GetComponent<TransformComponent>().Position = expectedPosition;
        ship.SetComponent(new PhysicsComponent(18f, expectedVelocity, new Vector3(0.1f, 0.2f, 0.3f)));
        ship.GetComponent<ShipControlComponent>().SetInput(new ShipControlState(0.75f, -0.25f, 0.5f, 0.1f, Strafe: 0.35f));
        ship.SetComponent(new SectorComponent(source.Id));
        source.Sectors.Register(ship, source.Id);

        SectorSnapshot captured = SectorSnapshotService.Capture(source);
        Assert.Equal(3, captured.Version);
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

            var destinationManager = new SectorRuntimeManager(galaxy, content);
            SectorRuntime destination = destinationManager.GetOrCreate(GalaxyRegistry.HomeSectorId);
            SectorSnapshotService.Restore(loaded, destination, content);

            Entity restored = Assert.Single(destination.Entities.All);
            Assert.Equal(ship.Id, restored.Id);
            Assert.Equal(ship.PrototypeId, restored.PrototypeId);
            Assert.Equal(expectedPosition, restored.GetComponent<TransformComponent>().Position);
            Assert.Equal(expectedVelocity, restored.GetComponent<PhysicsComponent>().LinearVelocity);
            Assert.Equal(source.Id, restored.GetComponent<SectorComponent>().Id);
            Assert.Equal(
                new ShipControlState(0.75f, -0.25f, 0.5f, 0.1f, Strafe: 0.35f),
                restored.GetComponent<ShipControlComponent>().Input);
            var restoredStructure = restored.GetComponent<ShipStructureComponent>().Structure;
            Assert.Equal(21, restoredStructure.Grid.SizeX);
            Assert.Equal(
                shipStructure.Grid.GetBlock(shipStructure.Core.X + 1, shipStructure.Core.Y, shipStructure.Core.Z),
                restoredStructure.Grid.GetBlock(restoredStructure.Core.X + 1, restoredStructure.Core.Y, restoredStructure.Core.Z));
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
            await store.SaveAsync(snapshot);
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
    public void Capture_RejectsComponentsWithoutPersistenceCodec()
    {
        var (runtime, _, _) = CreateRuntimeWithShip();
        Entity ship = Assert.Single(runtime.Entities.All);
        ship.AddComponent(new UnsupportedTestComponent());

        Assert.Throws<NotSupportedException>(() => SectorSnapshotService.Capture(runtime));
    }

    [Fact]
    public void Restore_RejectsIncompatibleContentHashBeforeCreatingEntities()
    {
        var (source, content, galaxy) = CreateRuntimeWithShip();
        SectorSnapshot snapshot = SectorSnapshotService.Capture(source) with { ContentHash = "different-content" };
        var destinationManager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime destination = destinationManager.GetOrCreate(GalaxyRegistry.HomeSectorId);

        Assert.Throws<InvalidDataException>(() => SectorSnapshotService.Restore(snapshot, destination, content));
        Assert.Empty(destination.Entities.All);
    }

    [Fact]
    public void BinaryCodec_RestoresVersionOneSnapshotsWithNeutralStrafe()
    {
        var (runtime, _, _) = CreateRuntimeWithShip();
        Entity ship = Assert.Single(runtime.Entities.All);
        ship.GetComponent<ShipControlComponent>().SetInput(
            new ShipControlState(0.5f, 0f, 0f, 0f, Strafe: 1f));

        SectorSnapshot legacy = SectorSnapshotService.Capture(runtime) with
        {
            Version = SectorSnapshotService.LegacyVersion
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
            null, null);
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

        SectorSnapshot captured = SectorSnapshotService.Capture(source);
        SectorEntitySnapshot entity = Assert.Single(captured.Entities);
        ShipStructureSnapshot structure = entity.Structure!;
        BlockCellSnapshot[] invalidBlocks = [.. structure.Blocks];
        invalidBlocks[0] = invalidBlocks[0] with { BlockId = ushort.MaxValue };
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
    public void Capture_RejectsAdaptiveDamageUntilItsTreeHasAPersistenceCodec()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var manager = new SectorRuntimeManager(galaxy, content);
        SectorRuntime runtime = manager.GetOrCreate(GalaxyRegistry.HomeSectorId);
        Entity ship = runtime.Entities.Spawn("ship_scout");
        var structure = new BlockStructure("Scout", 21, 13, 31, content.Blocks);
        ship.SetComponent(new ShipStructureComponent(structure));

        Assert.True(structure.TrySubdivideBlockAt(
            structure.Core.X, structure.Core.Y, structure.Core.Z, new Vector3(0.5f)));

        Assert.Throws<NotSupportedException>(() => SectorSnapshotService.Capture(runtime));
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

    private sealed class UnsupportedTestComponent : IComponent { }
}
