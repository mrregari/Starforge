using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameShared.Security;
using Starforge.Client;

namespace Starforge.Tests;

public sealed class LocalSaveIdentityMigrationTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void EmptySaveCreatesStableLocalOwnerId()
    {
        using var temp = new TemporaryDirectory();
        string saveDirectory = Path.Combine(temp.Path, "SinglePlayer");
        string profilesDirectory = Path.Combine(temp.Path, "profiles");

        Guid first = LocalSaveIdentityStore.LoadOrCreate(
            saveDirectory, profilesDirectory, temp.Path);
        Guid second = LocalSaveIdentityStore.LoadOrCreate(
            saveDirectory, profilesDirectory, temp.Path);

        Assert.NotEqual(Guid.Empty, first);
        Assert.Equal(first, second);
        Assert.Equal(first.ToString("D"), File.ReadAllText(Path.Combine(saveDirectory, "local-player-id")));
    }

    [Fact]
    public void SingleLegacyAccountPreservesItsPlayerId()
    {
        using var temp = new TemporaryDirectory();
        string saveDirectory = CreateSaveWithSector(temp.Path);
        string profilesDirectory = Path.Combine(temp.Path, "profiles");
        Guid previousPlayerId = Guid.NewGuid();
        WriteLegacyAccounts(saveDirectory, (previousPlayerId, "pilot_one"));

        Guid migrated = LocalSaveIdentityStore.LoadOrCreate(
            saveDirectory, profilesDirectory, temp.Path);

        Assert.Equal(previousPlayerId, migrated);

        File.Delete(Path.Combine(saveDirectory, "players", "accounts.json"));
        Guid afterMigration = LocalSaveIdentityStore.LoadOrCreate(
            saveDirectory, profilesDirectory, temp.Path);
        Assert.Equal(previousPlayerId, afterMigration);
    }

    [Fact]
    public void ExistingSaveWithoutResolvableOwnerFailsWithoutCreatingReplacementId()
    {
        using var temp = new TemporaryDirectory();
        string saveDirectory = CreateSaveWithSector(temp.Path);
        string profilesDirectory = Path.Combine(temp.Path, "profiles");
        WriteLegacyAccounts(saveDirectory);

        Assert.Throws<InvalidDataException>(() =>
            LocalSaveIdentityStore.LoadOrCreate(
                saveDirectory,
                profilesDirectory,
                temp.Path,
                Path.Combine(saveDirectory, "players", "identity-registry.json")));

        Assert.False(File.Exists(Path.Combine(saveDirectory, "local-player-id")));
    }

    [Fact]
    public void PreAccountEcdsaProfileMigratesPlayerIdFromLegacyIdentityRegistry()
    {
        using var temp = new TemporaryDirectory();
        string saveDirectory = CreateSaveWithSector(temp.Path);
        string profilesDirectory = Path.Combine(temp.Path, "profiles");
        Guid profileId = Guid.NewGuid();
        Guid previousPlayerId = Guid.NewGuid();
        string profileDirectory = Path.Combine(profilesDirectory, profileId.ToString("N"));
        Directory.CreateDirectory(profileDirectory);
        string keyPath = Path.Combine(profileDirectory, "player-key.pk8");

        byte[] publicKey;
        using (ECDsa key = PlayerKeyPairStore.LoadOrCreate(keyPath))
            publicKey = key.ExportSubjectPublicKeyInfo();

        try
        {
            WriteLegacyProfileManifest(profilesDirectory, profileId);
            string registryPath = Path.Combine(saveDirectory, "players", "identity-registry.json");
            File.WriteAllBytes(registryPath, JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = 1,
                identities = new[]
                {
                    new
                    {
                        playerId = previousPlayerId.ToString("D"),
                        publicKey = Convert.ToBase64String(publicKey)
                    }
                }
            }, JsonOptions));

            Guid migrated = LocalSaveIdentityStore.LoadOrCreate(
                saveDirectory, profilesDirectory, temp.Path, registryPath);

            Assert.Equal(previousPlayerId, migrated);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(publicKey);
        }
    }

    [Fact]
    public void MultipleLegacyAccountsSelectOnlyRememberedLocalServerSession()
    {
        using var temp = new TemporaryDirectory();
        string saveDirectory = CreateSaveWithSector(temp.Path);
        string profilesDirectory = Path.Combine(temp.Path, "profiles");
        Guid localPlayerId = Guid.NewGuid();
        Guid remotePlayerId = Guid.NewGuid();

        WriteLegacyAccounts(
            saveDirectory,
            (localPlayerId, "local_pilot"),
            (remotePlayerId, "remote_pilot"));

        WriteLegacyRememberedSession(
            profilesDirectory,
            "local",
            "local_pilot",
            host: "127.0.0.1",
            startLocalServer: true);
        WriteLegacyRememberedSession(
            profilesDirectory,
            "remote",
            "remote_pilot",
            host: "game.example.com",
            startLocalServer: false);

        Guid migrated = LocalSaveIdentityStore.LoadOrCreate(
            saveDirectory, profilesDirectory, temp.Path);

        Assert.Equal(localPlayerId, migrated);
    }

    [Fact]
    public void RemoteOnlyRememberedSessionCannotChooseLocalSaveOwner()
    {
        using var temp = new TemporaryDirectory();
        string saveDirectory = CreateSaveWithSector(temp.Path);
        string profilesDirectory = Path.Combine(temp.Path, "profiles");
        WriteLegacyAccounts(
            saveDirectory,
            (Guid.NewGuid(), "pilot_one"),
            (Guid.NewGuid(), "pilot_two"));

        WriteLegacyRememberedSession(
            profilesDirectory,
            "remote",
            "pilot_one",
            host: "game.example.com",
            startLocalServer: false);

        Assert.Throws<InvalidDataException>(() =>
            LocalSaveIdentityStore.LoadOrCreate(
                saveDirectory,
                profilesDirectory,
                temp.Path,
                Path.Combine(saveDirectory, "players", "identity-registry.json")));

        Assert.False(File.Exists(Path.Combine(saveDirectory, "local-player-id")));
    }

    private static string CreateSaveWithSector(string root)
    {
        string saveDirectory = Path.Combine(root, "SinglePlayer");
        string sectorsDirectory = Path.Combine(saveDirectory, "sectors");
        Directory.CreateDirectory(sectorsDirectory);
        File.WriteAllBytes(Path.Combine(sectorsDirectory, "sector-test.sfsave"), [1, 2, 3]);
        return saveDirectory;
    }

    private static void WriteLegacyAccounts(
        string saveDirectory,
        params (Guid PlayerId, string UserName)[] accounts)
    {
        string playersDirectory = Path.Combine(saveDirectory, "players");
        Directory.CreateDirectory(playersDirectory);
        File.WriteAllBytes(
            Path.Combine(playersDirectory, "accounts.json"),
            JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = 1,
                accounts = accounts.Select(account => new
                {
                    playerId = account.PlayerId.ToString("D"),
                    userName = account.UserName
                }).ToArray()
            }, JsonOptions));
    }

    private static void WriteLegacyProfileManifest(string profilesDirectory, Guid profileId)
    {
        Directory.CreateDirectory(profilesDirectory);
        File.WriteAllBytes(
            Path.Combine(profilesDirectory, "profiles.json"),
            JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = 1,
                profiles = new[]
                {
                    new
                    {
                        id = profileId.ToString("D"),
                        name = "Legacy",
                        createdAtUtc = DateTimeOffset.UtcNow
                    }
                }
            }, JsonOptions));
    }

    private static void WriteLegacyRememberedSession(
        string profilesDirectory,
        string profileFolder,
        string userName,
        string host,
        bool startLocalServer)
    {
        Guid profileId = Guid.NewGuid();
        string profileDirectory = Path.Combine(profilesDirectory, profileId.ToString("N"));
        Directory.CreateDirectory(profileDirectory);
        string keyPath = Path.Combine(profileDirectory, "player-key.pk8");

        byte[] privateKey;
        using (ECDsa key = PlayerKeyPairStore.LoadOrCreate(keyPath))
            privateKey = key.ExportPkcs8PrivateKey();

        byte[] context = Encoding.UTF8.GetBytes(
            "Starforge.RememberedLogin.v1\n" + profileId.ToString("D"));
        byte[] keyBytes = HMACSHA256.HashData(privateKey, context);
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(new
        {
            host,
            port = 7777,
            userName,
            accountPassword = "old-account-password",
            serverAccessPassword = startLocalServer ? "old-local-server-password" : "",
            startLocalServer
        }, JsonOptions);
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[16];
        try
        {
            using (var aes = new AesGcm(keyBytes, 16))
                aes.Encrypt(nonce, plaintext, ciphertext, tag, context);

            byte[] envelope = JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = 1,
                nonce,
                ciphertext,
                tag
            }, JsonOptions);
            try
            {
                File.WriteAllBytes(Path.Combine(profileDirectory, "remembered-login.json"), envelope);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(envelope);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateKey);
            CryptographicOperations.ZeroMemory(context);
            CryptographicOperations.ZeroMemory(keyBytes);
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(ciphertext);
            CryptographicOperations.ZeroMemory(tag);
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "Starforge.LocalSaveIdentityTests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
