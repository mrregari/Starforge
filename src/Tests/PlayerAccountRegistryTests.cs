using Starforge.Server.Security;
using Xunit;

namespace Starforge.Tests;

public sealed class PlayerAccountRegistryTests
{
    [Fact]
    public void RegisterAndAuthenticate_PersistAccountWithoutPlaintextPassword()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "accounts.json");
        Guid playerId = Guid.NewGuid();
        const string password = "Correct-Horse-Battery-2026!";
        try
        {
            PlayerAccount account;
            var registry = new PlayerAccountRegistry(path);
            {
                account = registry.Register("Pilot_One", password, playerId);
                Assert.True(registry.ContainsUserName("pilot_one"));
                PlayerAccount authenticated = Assert.IsType<PlayerAccount>(registry.Authenticate("PILOT_ONE", password));
                Assert.Equal(playerId, authenticated.PlayerId);
                Assert.Null(registry.Authenticate("pilot_one", "incorrect-password"));
                Assert.Throws<InvalidOperationException>(() => registry.Register("pilot_one", password, Guid.NewGuid()));
                Assert.Throws<InvalidOperationException>(() => registry.Register("another", password, playerId));
            }

            string saved = File.ReadAllText(path);
            Assert.False(saved.Contains(password, StringComparison.Ordinal));
            var restarted = new PlayerAccountRegistry(path);
            PlayerAccount restored = Assert.IsType<PlayerAccount>(restarted.Authenticate("Pilot_One", password));
            Assert.Equal(account.PlayerId, restored.PlayerId);
            Assert.Equal("Pilot_One", restored.UserName);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Register_DoesNotResolvePlayerIdWhenTheUserNameAlreadyExists()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            var registry = new PlayerAccountRegistry(Path.Combine(directory, "accounts.json"));
            const string password = "Correct-Horse-Battery-2026!";
            registry.Register("pilot", password, Guid.NewGuid());

            bool factoryInvoked = false;
            Assert.Throws<InvalidOperationException>(() => registry.Register(
                "PILOT",
                password,
                () =>
                {
                    factoryInvoked = true;
                    return Guid.NewGuid();
                }));
            Assert.False(factoryInvoked);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Register_AcceptsFourCharacterPasswordAndAuthenticatesAfterReload()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "accounts.json");
        try
        {
            var registry = new PlayerAccountRegistry(path);
            Guid playerId = Guid.NewGuid();
            registry.Register("short_pass", "a4!b", playerId);

            var restarted = new PlayerAccountRegistry(path);
            PlayerAccount restored = Assert.IsType<PlayerAccount>(
                restarted.Authenticate("short_pass", "a4!b"));
            Assert.Equal(playerId, restored.PlayerId);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Register_RejectsWeakPasswordsAndInvalidNames()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            var registry = new PlayerAccountRegistry(Path.Combine(directory, "accounts.json"));
            Assert.Throws<ArgumentException>(() => registry.Register("ab", "Correct-Horse-Battery!", Guid.NewGuid()));
            Assert.Throws<ArgumentException>(() => registry.Register("pilot", "abc", Guid.NewGuid()));
            Assert.Throws<ArgumentException>(() => registry.Register("пилот", "Correct-Horse-Battery!", Guid.NewGuid()));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "Starforge.AccountTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
