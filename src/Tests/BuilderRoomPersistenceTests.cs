using System.Security.Cryptography;
using System.Text;
using Engine.Structures;
using GameShared.Content;
using Starforge.Server.World;
using Xunit;

namespace Starforge.Tests;

public sealed class BuilderRoomPersistenceTests
{
    [Fact]
    public async Task EncryptedStore_RoundTripsBuilderRoomAcrossStoreRestart()
    {
        string directory = CreateTemporaryDirectory();
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);
        Guid playerId = Guid.NewGuid();
        GameContent content = ContentLoader.Load();
        BlockStructure source = CreateShip(content);
        BuilderRoomSnapshot snapshot = BuilderRoomSnapshotService.Capture(playerId, content.Hash, source);

        try
        {
            string filePath;
            using (var firstStore = new FileBuilderRoomStore(directory, key))
            {
                await firstStore.SaveAsync(snapshot);
                filePath = Assert.Single(Directory.GetFiles(directory, "*.sfbuilder"));
            }

            byte[] encryptedFile = await File.ReadAllBytesAsync(filePath);
            Assert.False(Encoding.UTF8.GetString(encryptedFile).Contains("block_hull", StringComparison.Ordinal));
            Assert.False(Encoding.UTF8.GetString(encryptedFile).Contains(content.Hash, StringComparison.Ordinal));
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                UnixFileMode mode = File.GetUnixFileMode(filePath);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            }

            using var restartedStore = new FileBuilderRoomStore(directory, key);
            BuilderRoomSnapshot restoredSnapshot = Assert.IsType<BuilderRoomSnapshot>(
                await restartedStore.LoadAsync(playerId));
            BlockStructure restored = BuilderRoomSnapshotService.Restore(
                restoredSnapshot, playerId, content.Hash, content.Blocks);

            Assert.Equal(2, restored.Stats.BlockCount);
            Assert.Equal(source.Grid.SizeX, restored.Grid.SizeX);
            Assert.Equal(source.Stats.Mass, restored.Stats.Mass, 4);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task Store_IsolatesPlayersAndRestoreRejectsForeignOwner()
    {
        string directory = CreateTemporaryDirectory();
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);
        Guid owner = Guid.NewGuid();
        Guid anotherPlayer = Guid.NewGuid();
        GameContent content = ContentLoader.Load();
        BuilderRoomSnapshot snapshot = BuilderRoomSnapshotService.Capture(owner, content.Hash, CreateShip(content));

        try
        {
            using var store = new FileBuilderRoomStore(directory, key);
            await store.SaveAsync(snapshot);

            Assert.NotNull(await store.LoadAsync(owner));
            Assert.Null(await store.LoadAsync(anotherPlayer));

            // Даже если файл владельца физически скопировать в слот другого PlayerId,
            // идентификатор из authenticated header не позволит выдать чужую комнату.
            string ownerPath = Assert.Single(Directory.GetFiles(directory, "*.sfbuilder"));
            string foreignPath = Path.Combine(directory, $"builder-{anotherPlayer:N}.sfbuilder");
            await File.Copy(ownerPath, foreignPath);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(anotherPlayer));

            Assert.Throws<InvalidDataException>(() =>
                BuilderRoomSnapshotService.Restore(snapshot, anotherPlayer, content.Hash, content.Blocks));
            Assert.Equal(2, Directory.GetFiles(directory, "*.sfbuilder").Length);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task Store_RejectsWrongEncryptionKeyAndTamperedAuthenticationTag()
    {
        string directory = CreateTemporaryDirectory();
        byte[] correctKey = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);
        byte[] wrongKey = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);
        Guid playerId = Guid.NewGuid();
        GameContent content = ContentLoader.Load();
        BuilderRoomSnapshot snapshot = BuilderRoomSnapshotService.Capture(playerId, content.Hash, CreateShip(content));

        try
        {
            using (var store = new FileBuilderRoomStore(directory, correctKey))
                await store.SaveAsync(snapshot);

            using (var wrongStore = new FileBuilderRoomStore(directory, wrongKey))
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => wrongStore.LoadAsync(playerId));
            }

            string path = Assert.Single(Directory.GetFiles(directory, "*.sfbuilder"));
            byte[] bytes = await File.ReadAllBytesAsync(path);
            bytes[^1] ^= 0x80;
            await File.WriteAllBytesAsync(path, bytes);

            using var tamperedStore = new FileBuilderRoomStore(directory, correctKey);
            await Assert.ThrowsAsync<InvalidDataException>(() => tamperedStore.LoadAsync(playerId));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(correctKey);
            CryptographicOperations.ZeroMemory(wrongKey);
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task SnapshotRestore_RejectsDifferentContentHash()
    {
        string directory = CreateTemporaryDirectory();
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);
        Guid playerId = Guid.NewGuid();
        GameContent content = ContentLoader.Load();
        BuilderRoomSnapshot snapshot = BuilderRoomSnapshotService.Capture(playerId, content.Hash, CreateShip(content));

        try
        {
            using var store = new FileBuilderRoomStore(directory, key);
            await store.SaveAsync(snapshot);
            BuilderRoomSnapshot loaded = (await store.LoadAsync(playerId))!;

            Assert.Throws<InvalidDataException>(() =>
                BuilderRoomSnapshotService.Restore(loaded, playerId, "different-content-hash", content.Blocks));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task ConcurrentSave_DoesNotAllowOlderCapturedStateToOverwriteNewerState()
    {
        string directory = CreateTemporaryDirectory();
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);
        Guid playerId = Guid.NewGuid();
        GameContent content = ContentLoader.Load();
        BlockStructure earlierStructure = CreateShip(content);
        BuilderRoomSnapshot earlier = BuilderRoomSnapshotService.Capture(playerId, content.Hash, earlierStructure);
        Assert.True(earlierStructure.PlaceBlockAt(
            earlierStructure.Core.X + 2, earlierStructure.Core.Y, earlierStructure.Core.Z, "block_hull"));
        BuilderRoomSnapshot later = BuilderRoomSnapshotService.Capture(playerId, content.Hash, earlierStructure)
            with { SavedAtUtc = earlier.SavedAtUtc.AddSeconds(2) };

        try
        {
            using var store = new FileBuilderRoomStore(directory, key);
            BuilderRoomSnapshot[] competingSnapshots = Enumerable.Range(1, 32)
                .Select(seconds => later with { SavedAtUtc = earlier.SavedAtUtc.AddSeconds(seconds) })
                .ToArray();
            await Task.WhenAll(competingSnapshots
                .Select(snapshot => store.SaveAsync(snapshot))
                .Append(store.SaveAsync(earlier)));

            BuilderRoomSnapshot loaded = (await store.LoadAsync(playerId))!;
            BlockStructure restored = BuilderRoomSnapshotService.Restore(
                loaded, playerId, content.Hash, content.Blocks);
            Assert.Equal(3, restored.Stats.BlockCount);
            Assert.Equal(earlier.SavedAtUtc.AddSeconds(32), loaded.SavedAtUtc);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void SnapshotService_RejectsEmptyIdentityAndUnsupportedVersion()
    {
        GameContent content = ContentLoader.Load();
        BuilderRoomSnapshot snapshot = BuilderRoomSnapshotService.Capture(
            Guid.NewGuid(), content.Hash, CreateShip(content));

        Assert.Throws<ArgumentException>(() =>
            BuilderRoomSnapshotService.Capture(Guid.Empty, content.Hash, CreateShip(content)));
        Assert.Throws<InvalidDataException>(() =>
            BuilderRoomSnapshotService.Validate(snapshot with { Version = snapshot.Version + 1 }));
        Assert.Throws<InvalidDataException>(() =>
            BuilderRoomSnapshotService.Validate(snapshot with { PlayerId = Guid.Empty }));
    }

    private static BlockStructure CreateShip(GameContent content)
    {
        var structure = new BlockStructure("Builder persistence test", 9, 9, 9, content.Blocks);
        Assert.True(structure.PlaceBlockAt(
            structure.Core.X + 1, structure.Core.Y, structure.Core.Z, "block_hull"));
        return structure;
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "starforge-builder-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }
}
