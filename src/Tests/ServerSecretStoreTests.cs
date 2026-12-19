using System.Security.Cryptography;
using Starforge.Server.Security;
using Xunit;

namespace Starforge.Tests;

public sealed class ServerSecretStoreTests
{
    [Fact]
    public void Keys_AreGeneratedIndependentlyAndPersistAcrossRestart()
    {
        string directory = CreateTemporaryDirectory();
        byte[]? worldKey = null;
        byte[]? builderKey = null;
        try
        {
            var store = new ServerSecretStore(directory, _ => null);
            worldKey = store.LoadOrCreateKey("world-save.key", null, "секторов", encryptedDataExists: false);
            builderKey = store.LoadOrCreateKey("builder-save.key", null, "Builder", encryptedDataExists: false);

            Assert.Equal(32, worldKey.Length);
            Assert.Equal(32, builderKey.Length);
            Assert.False(CryptographicOperations.FixedTimeEquals(worldKey, builderKey));

            var restarted = new ServerSecretStore(directory, _ => null);
            byte[] reloadedWorld = restarted.LoadOrCreateKey(
                "world-save.key", null, "секторов", encryptedDataExists: true);
            byte[] reloadedBuilder = restarted.LoadOrCreateKey(
                "builder-save.key", null, "Builder", encryptedDataExists: true);
            try
            {
                Assert.Equal(worldKey, reloadedWorld);
                Assert.Equal(builderKey, reloadedBuilder);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(reloadedWorld);
                CryptographicOperations.ZeroMemory(reloadedBuilder);
            }

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                string keyDirectory = Path.Combine(directory, "keys");
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(keyDirectory));
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(Path.Combine(keyDirectory, "world-save.key")));
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(Path.Combine(keyDirectory, "builder-save.key")));
            }
        }
        finally
        {
            if (worldKey is not null)
                CryptographicOperations.ZeroMemory(worldKey);
            if (builderKey is not null)
                CryptographicOperations.ZeroMemory(builderKey);
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void LegacyEnvironmentKey_IsMigratedWithoutChangingItsBytes()
    {
        string directory = CreateTemporaryDirectory();
        byte[] legacyKey = RandomNumberGenerator.GetBytes(ServerSecretStore.KeySizeBytes);
        byte[]? migrated = null;
        try
        {
            string encoded = Convert.ToBase64String(legacyKey);
            var firstStore = new ServerSecretStore(
                directory,
                name => name == "STARFORGE_WORLD_SAVE_KEY" ? encoded : null);

            migrated = firstStore.LoadOrCreateKey(
                "world-save.key",
                "STARFORGE_WORLD_SAVE_KEY",
                "секторов",
                encryptedDataExists: true);
            Assert.Equal(legacyKey, migrated);

            var restarted = new ServerSecretStore(directory, _ => null);
            byte[] loaded = restarted.LoadOrCreateKey(
                "world-save.key",
                "STARFORGE_WORLD_SAVE_KEY",
                "секторов",
                encryptedDataExists: true);
            try { Assert.Equal(legacyKey, loaded); }
            finally { CryptographicOperations.ZeroMemory(loaded); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(legacyKey);
            if (migrated is not null)
                CryptographicOperations.ZeroMemory(migrated);
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void ExistingEncryptedDataWithoutItsKey_FailsClosed()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            string sectors = Path.Combine(directory, "sectors");
            Directory.CreateDirectory(sectors);
            WritePlaceholder(Path.Combine(sectors, "sector-test.sfsave"));

            Assert.True(ServerSecretStore.HasEncryptedFiles(sectors, "*.sfsave"));
            var store = new ServerSecretStore(directory, _ => null);
            Assert.Throws<InvalidOperationException>(() => store.LoadOrCreateKey(
                "world-save.key",
                "STARFORGE_WORLD_SAVE_KEY",
                "секторов",
                encryptedDataExists: true));
            Assert.False(File.Exists(Path.Combine(directory, "keys", "world-save.key")));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void DifferentLegacyKey_DoesNotReplaceExistingStoredKey()
    {
        string directory = CreateTemporaryDirectory();
        byte[]? original = null;
        byte[] replacement = RandomNumberGenerator.GetBytes(ServerSecretStore.KeySizeBytes);
        try
        {
            var initialStore = new ServerSecretStore(directory, _ => null);
            original = initialStore.LoadOrCreateKey(
                "builder-save.key", null, "Builder", encryptedDataExists: false);

            string encodedReplacement = Convert.ToBase64String(replacement);
            var conflictingStore = new ServerSecretStore(
                directory,
                name => name == "STARFORGE_BUILDER_SAVE_KEY" ? encodedReplacement : null);

            Assert.Throws<InvalidOperationException>(() => conflictingStore.LoadOrCreateKey(
                "builder-save.key",
                "STARFORGE_BUILDER_SAVE_KEY",
                "Builder",
                encryptedDataExists: true));

            var verifyStore = new ServerSecretStore(directory, _ => null);
            byte[] persisted = verifyStore.LoadOrCreateKey(
                "builder-save.key", null, "Builder", encryptedDataExists: true);
            try { Assert.Equal(original, persisted); }
            finally { CryptographicOperations.ZeroMemory(persisted); }
        }
        finally
        {
            if (original is not null)
                CryptographicOperations.ZeroMemory(original);
            CryptographicOperations.ZeroMemory(replacement);
            DeleteDirectory(directory);
        }
    }

    private static void WritePlaceholder(string path) =>
        File.WriteAllBytes(path, [0x53, 0x46, 0x47]);

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "starforge-secret-store-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }
}
