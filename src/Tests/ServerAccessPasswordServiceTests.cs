using System.Security.Cryptography;
using GameShared.Networking;
using Xunit;

namespace Starforge.Tests;

public sealed class ServerAccessPasswordServiceTests
{
    [Fact]
    public void CorrectPassword_CompletesMutuallyAuthenticatedSession()
    {
        string directory = CreateTemporaryDirectory();
        const string password = "local-server-access-42!";
        try
        {
            ServerAccessPasswordService server =
                ServerAccessPasswordService.CreateOrLoad(directory, password);
            ServerAccessClientLoginState clientState =
                ServerAccessPasswordProtocol.StartClientLogin(password);

            Assert.True(server.TryStartServerLogin(
                clientState.LoginRequest,
                out string serverState,
                out string loginResponse));

            Assert.True(ServerAccessPasswordProtocol.TryFinishClientLogin(
                clientState,
                loginResponse,
                password,
                out string finishRequest,
                out byte[] clientKey));

            try
            {
                Assert.True(server.TryFinishServerLogin(serverState, finishRequest, out byte[] serverKey));
                try { Assert.Equal(clientKey, serverKey); }
                finally { CryptographicOperations.ZeroMemory(serverKey); }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clientKey);
            }
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void WrongPassword_DoesNotProduceClientSessionKey()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            ServerAccessPasswordService server =
                ServerAccessPasswordService.CreateOrLoad(directory, "correct-server-password!");
            ServerAccessClientLoginState clientState =
                ServerAccessPasswordProtocol.StartClientLogin("incorrect-server-password!");

            Assert.True(server.TryStartServerLogin(
                clientState.LoginRequest,
                out _,
                out string loginResponse));

            Assert.False(ServerAccessPasswordProtocol.TryFinishClientLogin(
                clientState,
                loginResponse,
                "incorrect-server-password!",
                out _,
                out byte[] clientKey));
            CryptographicOperations.ZeroMemory(clientKey);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void ServerSetup_IsPersistedButPlaintextPasswordIsNot()
    {
        string directory = CreateTemporaryDirectory();
        const string password = "never-store-this-password";
        try
        {
            _ = ServerAccessPasswordService.CreateOrLoad(directory, password);
            string setupPath = Path.Combine(directory, "security", "server-access-opaque-setup.txt");
            Assert.True(File.Exists(setupPath));
            Assert.DoesNotContain(password, File.ReadAllText(setupPath));

            _ = ServerAccessPasswordService.CreateOrLoad(directory, "a-different-server-password");
            Assert.True(File.Exists(setupPath));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void WeakOrMalformedPassword_IsRejected()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            Assert.Throws<ArgumentException>(() =>
                ServerAccessPasswordService.CreateOrLoad(directory, "short"));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "starforge-server-access-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }
}
