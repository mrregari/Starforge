using System.Text;
using GameShared.Security;
using Starforge.Client;
using Xunit;

namespace Starforge.Tests;

public sealed class RememberedLoginStoreTests
{
    [Fact]
    public void SaveAndLoad_RestoresCredentialsWithoutPlaintextOnDisk()
    {
        string root = CreateTemporaryDirectory();
        string legacyKeyPath = Path.Combine(root, "legacy", "player-key.pk8");
        try
        {
            var profiles = new PlayerProfileStore(Path.Combine(root, "profiles"), legacyKeyPath);
            profiles.CreateProfile("Основной");
            PlayerProfile profile = profiles.CreateProfile("Дополнительный");
            var store = new RememberedLoginStore(profiles);
            var expected = new RememberedLogin(
                "game.example.net",
                7777,
                "pilot_one",
                "a4!b",
                "private-server-secret",
                StartLocalServer: false);

            store.Save(profile.Id, expected);

            string savedPath = Path.Combine(
                Path.GetDirectoryName(profiles.GetPrivateKeyPath(profile.Id))!,
                "remembered-login.json");
            string onDisk = File.ReadAllText(savedPath, Encoding.UTF8);
            Assert.DoesNotContain(expected.AccountPassword, onDisk, StringComparison.Ordinal);
            Assert.DoesNotContain(expected.ServerAccessPassword, onDisk, StringComparison.Ordinal);

            var reloadedProfiles = new PlayerProfileStore(Path.Combine(root, "profiles"), legacyKeyPath);
            var reloadedStore = new RememberedLoginStore(reloadedProfiles);
            Assert.Equal(expected, reloadedStore.Load(profile.Id));
            Assert.Equal(profile.Id, reloadedStore.GetLastUsedProfileId());
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LocalServerSession_RetainsLocalLaunchChoice()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            var profiles = new PlayerProfileStore(
                Path.Combine(root, "profiles"), Path.Combine(root, "legacy", "player-key.pk8"));
            PlayerProfile profile = profiles.CreateProfile("Локальный");
            var store = new RememberedLoginStore(profiles);
            var expected = new RememberedLogin(
                "127.0.0.1", 7777, "pilot_one", "a4!b",
                "local-server-access-2026", StartLocalServer: true);

            store.Save(profile.Id, expected);

            Assert.Equal(expected, store.Load(profile.Id));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Clear_RemovesRememberedSession()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            var profiles = new PlayerProfileStore(
                Path.Combine(root, "profiles"), Path.Combine(root, "legacy", "player-key.pk8"));
            PlayerProfile profile = profiles.CreateProfile("Пилот");
            var store = new RememberedLoginStore(profiles);
            store.Save(profile.Id, new RememberedLogin(
                "127.0.0.1", 7777, "pilot_one", "a4!b", "", StartLocalServer: false));

            store.Clear(profile.Id);

            Assert.Null(store.Load(profile.Id));
            Assert.Null(store.GetLastUsedProfileId());
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "Starforge.RememberedLoginTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
