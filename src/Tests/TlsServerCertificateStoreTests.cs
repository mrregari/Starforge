using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using GameShared.Networking;
using Starforge.Server.Security;
using Xunit;

namespace Starforge.Tests;

public sealed class TlsServerCertificateStoreTests
{
    [Fact]
    public void GeneratedCertificate_PersistsAcrossServerRestart()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            string identityPath = TlsServerCertificateStore.GetIdentityPath(directory);
            string firstPin;
            using (X509Certificate2 first = TlsServerCertificateStore.LoadOrCreate(directory))
            {
                Assert.True(first.HasPrivateKey);
                firstPin = CertificatePin.Compute(first);
            }

            Assert.True(File.Exists(identityPath));
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(Path.GetDirectoryName(identityPath)!));
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(identityPath));
            }

            using X509Certificate2 restarted = TlsServerCertificateStore.LoadOrCreate(directory);
            Assert.True(restarted.HasPrivateKey);
            Assert.Equal(firstPin, CertificatePin.Compute(restarted));
            Assert.Contains("localhost", restarted.GetNameInfo(X509NameType.DnsName, false));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void ExistingPfx_IsMigratedWithoutChangingCertificateFingerprint()
    {
        string directory = CreateTemporaryDirectory();
        string serverData = Path.Combine(directory, "server");
        string legacyPfxPath = Path.Combine(directory, "legacy-server.pfx");
        const string password = "legacy-test-password";
        try
        {
            using X509Certificate2 legacyCertificate = CreateLegacyCertificate();
            byte[] pfx = legacyCertificate.Export(X509ContentType.Pfx, password);
            try { File.WriteAllBytes(legacyPfxPath, pfx); }
            finally { CryptographicOperations.ZeroMemory(pfx); }

            string expectedPin = CertificatePin.Compute(legacyCertificate);
            using (X509Certificate2 migrated = TlsServerCertificateStore.LoadOrCreate(
                serverData, legacyPfxPath, password))
            {
                Assert.True(migrated.HasPrivateKey);
                Assert.Equal(expectedPin, CertificatePin.Compute(migrated));
            }

            using X509Certificate2 restarted = TlsServerCertificateStore.LoadOrCreate(serverData);
            Assert.Equal(expectedPin, CertificatePin.Compute(restarted));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void CorruptExistingIdentity_IsRejectedInsteadOfSilentlyRegenerated()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            string identityPath = TlsServerCertificateStore.GetIdentityPath(directory);
            Directory.CreateDirectory(Path.GetDirectoryName(identityPath)!);
            File.WriteAllBytes(identityPath, [1, 2, 3, 4, 5]);

            Assert.Throws<InvalidDataException>(() =>
                TlsServerCertificateStore.LoadOrCreate(directory));
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, File.ReadAllBytes(identityPath));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void AcmeIssuedCertificate_ReplacesLocalIdentityAndPersistsFullChain()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            using var provider = new TlsServerCertificateProvider(directory);
            string localPin = CertificatePin.Compute(provider.CurrentCertificate);
            using (var issued = CreateAcmeCertificate("game.example.test"))
            {
                provider.InstallIssued(issued.Leaf, issued.FullChainPem, "game.example.test");
                Assert.NotEqual(localPin, CertificatePin.Compute(provider.CurrentCertificate));
                Assert.True(provider.CurrentCertificate.HasPrivateKey);
                Assert.True(File.Exists(TlsServerCertificateStore.GetChainPath(directory)));
                Assert.NotNull(provider.CurrentContext);
            }

            using var restarted = new TlsServerCertificateProvider(directory);
            Assert.Equal(
                CertificatePin.Compute(provider.CurrentCertificate),
                CertificatePin.Compute(restarted.CurrentCertificate));
            Assert.True(restarted.CurrentCertificate.HasPrivateKey);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void AcmeIssuedCertificate_WithWrongSan_IsRejectedWithoutReplacingIdentity()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            using var provider = new TlsServerCertificateProvider(directory);
            string originalPin = CertificatePin.Compute(provider.CurrentCertificate);
            using var issued = CreateAcmeCertificate("wrong.example.test");

            Assert.Throws<CryptographicException>(() =>
                provider.InstallIssued(issued.Leaf, issued.FullChainPem, "game.example.test"));
            Assert.Equal(originalPin, CertificatePin.Compute(provider.CurrentCertificate));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    private static AcmeCertificateFixture CreateAcmeCertificate(string domain)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using RSA caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest(
            "CN=Starforge Test Issuer", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        using X509Certificate2 ca = caRequest.CreateSelfSigned(now.AddDays(-1), now.AddDays(120));

        using RSA leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest(
            $"CN={domain}", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var eku = new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") };
        leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(eku, true));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(domain);
        leafRequest.CertificateExtensions.Add(names.Build());

        using X509Certificate2 publicLeaf = leafRequest.Create(
            ca, now.AddMinutes(-5), now.AddDays(60), [1, 2, 3, 4, 5, 6, 7, 8]);
        X509Certificate2 leaf = publicLeaf.CopyWithPrivateKey(leafKey);
        string chainPem = leaf.ExportCertificatePem() + Environment.NewLine + ca.ExportCertificatePem();
        return new AcmeCertificateFixture(leaf, chainPem);
    }

    private sealed class AcmeCertificateFixture(X509Certificate2 leaf, string fullChainPem) : IDisposable
    {
        public X509Certificate2 Leaf { get; } = leaf;
        public string FullChainPem { get; } = fullChainPem;
        public void Dispose() => Leaf.Dispose();
    }

    private static X509Certificate2 CreateLegacyCertificate()
    {
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=legacy-starforge",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddMinutes(-1), now.AddYears(2));
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "starforge-tls-store-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }
}
