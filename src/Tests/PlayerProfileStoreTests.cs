using System.Security.Cryptography;
using GameShared.Security;
using Xunit;

namespace Starforge.Tests;

public sealed class PlayerProfileStoreTests
{
    [Fact]
    public void CreateProfile_CreatesIndependentPersistentIdentities()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            var store = new PlayerProfileStore(root, Path.Combine(root, "legacy", "missing.pk8"));
            PlayerProfile first = store.CreateProfile("Основной");
            PlayerProfile second = store.CreateProfile("Тестовый");

            Assert.NotEqual(first.Id, second.Id);
            Assert.Equal(2, store.GetProfiles().Count);

            byte[] firstPublicKey;
            byte[] secondPublicKey;
            using (ECDsa firstKey = PlayerKeyPairStore.LoadExisting(store.GetPrivateKeyPath(first.Id)))
                firstPublicKey = firstKey.ExportSubjectPublicKeyInfo();
            using (ECDsa secondKey = PlayerKeyPairStore.LoadExisting(store.GetPrivateKeyPath(second.Id)))
                secondPublicKey = secondKey.ExportSubjectPublicKeyInfo();

            Assert.NotEqual(Convert.ToBase64String(firstPublicKey), Convert.ToBase64String(secondPublicKey));

            using var reloaded = new PlayerProfileStore(root, Path.Combine(root, "legacy", "missing.pk8"));
            Assert.Equal(
                store.GetProfiles().OrderBy(profile => profile.Id),
                reloaded.GetProfiles().OrderBy(profile => profile.Id));
            using ECDsa persistedFirstKey = PlayerKeyPairStore.LoadExisting(reloaded.GetPrivateKeyPath(first.Id));
            Assert.Equal(firstPublicKey, persistedFirstKey.ExportSubjectPublicKeyInfo());

            CryptographicOperations.ZeroMemory(firstPublicKey);
            CryptographicOperations.ZeroMemory(secondPublicKey);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public void FirstRun_MigratesLegacySinglePlayerKeyWithoutChangingIdentity()
    {
        string root = CreateTemporaryDirectory();
        string legacyDirectory = Path.Combine(root, "legacy");
        Directory.CreateDirectory(legacyDirectory);
        string legacyPath = Path.Combine(legacyDirectory, "player-key.pk8");

        try
        {
            byte[] expectedPublicKey;
            using (ECDsa legacy = PlayerKeyPairStore.LoadOrCreate(legacyPath))
                expectedPublicKey = legacy.ExportSubjectPublicKeyInfo();

            var store = new PlayerProfileStore(Path.Combine(root, "profiles"), legacyPath);
            PlayerProfile profile = Assert.Single(store.GetProfiles());
            Assert.Equal("Основной профиль", profile.Name);
            Assert.False(File.Exists(legacyPath));

            using ECDsa migrated = PlayerKeyPairStore.LoadExisting(store.GetPrivateKeyPath(profile.Id));
            Assert.Equal(expectedPublicKey, migrated.ExportSubjectPublicKeyInfo());

            CryptographicOperations.ZeroMemory(expectedPublicKey);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public void MissingProfileKey_FailsClosedInsteadOfGeneratingNewIdentity()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            var store = new PlayerProfileStore(root, Path.Combine(root, "legacy", "missing.pk8"));
            PlayerProfile profile = store.CreateProfile("Пилот");
            string keyPath = store.GetPrivateKeyPath(profile.Id);
            File.Delete(keyPath);

            Assert.Throws<InvalidDataException>(
                () => new PlayerProfileStore(root, Path.Combine(root, "legacy", "missing.pk8")));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public void RenameAndDelete_OnlyAffectSelectedProfile()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            var store = new PlayerProfileStore(root, Path.Combine(root, "legacy", "missing.pk8"));
            PlayerProfile first = store.CreateProfile("Первый");
            PlayerProfile second = store.CreateProfile("Второй");

            PlayerProfile renamed = store.RenameProfile(first.Id, "Командир");
            Assert.Equal("Командир", renamed.Name);
            Assert.Throws<InvalidOperationException>(() => store.RenameProfile(first.Id, "Второй"));

            string deletedKeyPath = store.GetPrivateKeyPath(second.Id);
            store.DeleteProfile(second.Id);
            Assert.Single(store.GetProfiles());
            Assert.False(File.Exists(deletedKeyPath));
            Assert.Throws<KeyNotFoundException>(() => store.GetPrivateKeyPath(second.Id));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    [Fact]
    public void CreateProfile_RejectsDuplicateNamesIgnoringCase()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            var store = new PlayerProfileStore(root, Path.Combine(root, "legacy", "missing.pk8"));
            store.CreateProfile("Alpha");
            Assert.Throws<InvalidOperationException>(() => store.CreateProfile("alpha"));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "Starforge.ProfileTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTemporaryDirectory(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }
}
