using System.Security.Authentication;
using GameShared.Networking;
using Xunit;

namespace Starforge.Tests;

public sealed class ServerCertificatePinStoreTests
{
    [Fact]
    public void TrustedFingerprintFromIndependentChannel_IsPersistedAndScopedToHostPort()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "server-pins.json");
        string fingerprint = new string('C', 64);
        try
        {
            var store = new ServerCertificatePinStore(path);
            Assert.Equal(
                fingerprint,
                store.TrustFromTrustedChannel("Starforge.Test", 7777, fingerprint));

            var reloaded = new ServerCertificatePinStore(path);
            Assert.Equal(
                fingerprint,
                reloaded.GetOrTrust(
                    "starforge.test",
                    7777,
                    fingerprint,
                    new StringReader(string.Empty),
                    new StringWriter()));

            Assert.Throws<AuthenticationException>(() =>
                store.TrustFromTrustedChannel("starforge.test", 7777, "not-a-fingerprint"));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void FirstConnection_RequiresManualFingerprintConfirmationAndPersistsPin()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "server-pins.json");
        string fingerprint = new string('A', 64);
        try
        {
            var firstStore = new ServerCertificatePinStore(path);
            using var input = new StringReader(fingerprint + Environment.NewLine);
            using var output = new StringWriter();

            string trusted = firstStore.GetOrTrust(
                "Example.COM",
                7777,
                fingerprint,
                input,
                output);

            Assert.Equal(fingerprint, trusted);
            Assert.Contains("Сверьте новый отпечаток", output.ToString());
            Assert.Contains("Отпечаток сохранён", output.ToString());
            Assert.True(File.Exists(path));

            var restartedStore = new ServerCertificatePinStore(path);
            string reloaded = restartedStore.GetOrTrust(
                "example.com",
                7777,
                fingerprint,
                new StringReader(string.Empty),
                new StringWriter());
            Assert.Equal(fingerprint, reloaded);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void WrongConfirmation_DoesNotTrustNewCertificateOrReplaceStoredPin()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "server-pins.json");
        string oldFingerprint = new string('A', 64);
        string newFingerprint = new string('B', 64);
        try
        {
            var store = new ServerCertificatePinStore(path);
            Assert.Equal(oldFingerprint, store.GetOrTrust(
                "starforge.test",
                7777,
                oldFingerprint,
                new StringReader(oldFingerprint + Environment.NewLine),
                new StringWriter()));

            Assert.Throws<AuthenticationException>(() => store.GetOrTrust(
                "starforge.test",
                7777,
                newFingerprint,
                new StringReader(new string('C', 64) + Environment.NewLine),
                new StringWriter()));

            Assert.Equal(oldFingerprint, new ServerCertificatePinStore(path).GetOrTrust(
                "starforge.test",
                7777,
                oldFingerprint,
                new StringReader(string.Empty),
                new StringWriter()));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void PlannedCertificateRotation_RequiresAndAcceptsExactNewFingerprintConfirmation()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "server-pins.json");
        string oldFingerprint = new string('A', 64);
        string newFingerprint = new string('B', 64);
        try
        {
            var store = new ServerCertificatePinStore(path);
            _ = store.GetOrTrust(
                "starforge.test",
                7777,
                oldFingerprint,
                new StringReader(oldFingerprint + Environment.NewLine),
                new StringWriter());

            string rotated = store.GetOrTrust(
                "starforge.test",
                7777,
                newFingerprint,
                new StringReader(newFingerprint + Environment.NewLine),
                new StringWriter());

            Assert.Equal(newFingerprint, rotated);
            Assert.Equal(newFingerprint, new ServerCertificatePinStore(path).GetOrTrust(
                "starforge.test",
                7777,
                newFingerprint,
                new StringReader(string.Empty),
                new StringWriter()));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void Pins_AreScopedToHostAndPort()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "server-pins.json");
        string fingerprint = new string('A', 64);
        try
        {
            var store = new ServerCertificatePinStore(path);
            _ = store.GetOrTrust(
                "127.0.0.1",
                7777,
                fingerprint,
                new StringReader(fingerprint + Environment.NewLine),
                new StringWriter());

            string secondServer = store.GetOrTrust(
                "127.0.0.1",
                7778,
                fingerprint,
                new StringReader(fingerprint + Environment.NewLine),
                new StringWriter());
            Assert.Equal(fingerprint, secondServer);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "starforge-pin-store-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }
}
