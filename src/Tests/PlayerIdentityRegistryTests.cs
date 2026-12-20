using System.Security.Cryptography;
using System.Text;
using Starforge.Server.Security;
using Xunit;

namespace Starforge.Tests;

public sealed class PlayerIdentityRegistryTests
{
    [Fact]
    public void ValidProof_RegistersStableIdentity_AndSurvivesRestart()
    {
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "players.json");
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] publicKey = key.ExportSubjectPublicKeyInfo();

        try
        {
            Guid playerId;
            using (var registry = new TestRegistry(path))
            {
                PlayerAuthenticationChallenge challenge = registry.Value.BeginChallenge(publicKey);
                PlayerIdentity identity = registry.Value.CompleteChallenge(
                    challenge.ChallengeId,
                    Sign(key, challenge));
                playerId = identity.PlayerId;
                Assert.NotEqual(Guid.Empty, playerId);
                Assert.True(registry.Value.TryGetPlayerId(publicKey, out Guid storedId));
                Assert.Equal(playerId, storedId);
            }

            using var restarted = new TestRegistry(path);
            PlayerAuthenticationChallenge nextChallenge = restarted.Value.BeginChallenge(publicKey);
            PlayerIdentity restored = restarted.Value.CompleteChallenge(
                nextChallenge.ChallengeId,
                Sign(key, nextChallenge));
            Assert.Equal(playerId, restored.PlayerId);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(publicKey);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void CancelledChallenge_IsRemovedAndCannotBeCompleted()
    {
        string directory = CreateTemporaryDirectory();
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] publicKey = key.ExportSubjectPublicKeyInfo();
        try
        {
            using var registry = new TestRegistry(Path.Combine(directory, "players.json"));
            PlayerAuthenticationChallenge challenge = registry.Value.BeginChallenge(publicKey);
            Assert.True(registry.Value.CancelChallenge(challenge.ChallengeId));
            Assert.False(registry.Value.CancelChallenge(challenge.ChallengeId));
            Assert.Throws<CryptographicException>(
                () => registry.Value.CompleteChallenge(challenge.ChallengeId, new byte[64]));
            Assert.False(registry.Value.TryGetPlayerId(publicKey, out _));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(publicKey);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ReplayedChallenge_IsRejected()
    {
        string directory = CreateTemporaryDirectory();
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] publicKey = key.ExportSubjectPublicKeyInfo();
        try
        {
            using var registry = new TestRegistry(Path.Combine(directory, "players.json"));
            PlayerAuthenticationChallenge challenge = registry.Value.BeginChallenge(publicKey);
            byte[] signature = Sign(key, challenge);
            registry.Value.CompleteChallenge(challenge.ChallengeId, signature);
            Assert.Throws<CryptographicException>(
                () => registry.Value.CompleteChallenge(challenge.ChallengeId, signature));
            CryptographicOperations.ZeroMemory(signature);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(publicKey);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void InvalidSignature_DoesNotRegisterIdentity_AndConsumesChallenge()
    {
        string directory = CreateTemporaryDirectory();
        using ECDsa owner = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa attacker = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] publicKey = owner.ExportSubjectPublicKeyInfo();
        try
        {
            using var registry = new TestRegistry(Path.Combine(directory, "players.json"));
            PlayerAuthenticationChallenge challenge = registry.Value.BeginChallenge(publicKey);
            byte[] forged = Sign(attacker, challenge);
            Assert.Throws<CryptographicException>(
                () => registry.Value.CompleteChallenge(challenge.ChallengeId, forged));
            Assert.False(registry.Value.TryGetPlayerId(publicKey, out _));
            Assert.Throws<CryptographicException>(
                () => registry.Value.CompleteChallenge(challenge.ChallengeId, forged));
            CryptographicOperations.ZeroMemory(forged);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(publicKey);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void DifferentDeviceKeys_CanBeLinkedToOneAccountPlayerId()
    {
        string directory = CreateTemporaryDirectory();
        using ECDsa firstDevice = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa secondDevice = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] firstPublicKey = firstDevice.ExportSubjectPublicKeyInfo();
        byte[] secondPublicKey = secondDevice.ExportSubjectPublicKeyInfo();
        Guid accountPlayerId = Guid.NewGuid();
        try
        {
            using (var registry = new TestRegistry(Path.Combine(directory, "players.json")))
            {
                PlayerAuthenticationChallenge first = registry.Value.BeginChallenge(firstPublicKey);
                PlayerIdentity firstIdentity = registry.Value.CompleteChallenge(
                    first.ChallengeId, Sign(firstDevice, first), accountPlayerId);
                PlayerAuthenticationChallenge second = registry.Value.BeginChallenge(secondPublicKey);
                PlayerIdentity secondIdentity = registry.Value.CompleteChallenge(
                    second.ChallengeId, Sign(secondDevice, second), accountPlayerId);

                Assert.Equal(accountPlayerId, firstIdentity.PlayerId);
                Assert.Equal(firstIdentity.PlayerId, secondIdentity.PlayerId);
                Assert.True(registry.Value.TryGetPlayerId(firstPublicKey, out Guid firstStored));
                Assert.True(registry.Value.TryGetPlayerId(secondPublicKey, out Guid secondStored));
                Assert.Equal(accountPlayerId, firstStored);
                Assert.Equal(accountPlayerId, secondStored);
            }

            using var restarted = new TestRegistry(Path.Combine(directory, "players.json"));
            Assert.True(restarted.Value.TryGetPlayerId(firstPublicKey, out Guid restoredFirst));
            Assert.True(restarted.Value.TryGetPlayerId(secondPublicKey, out Guid restoredSecond));
            Assert.Equal(accountPlayerId, restoredFirst);
            Assert.Equal(accountPlayerId, restoredSecond);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(firstPublicKey);
            CryptographicOperations.ZeroMemory(secondPublicKey);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ExistingDeviceKey_CannotBeRelinkedToAnotherAccount()
    {
        string directory = CreateTemporaryDirectory();
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] publicKey = key.ExportSubjectPublicKeyInfo();
        try
        {
            using var registry = new TestRegistry(Path.Combine(directory, "players.json"));
            PlayerAuthenticationChallenge first = registry.Value.BeginChallenge(publicKey);
            Guid originalPlayerId = Guid.NewGuid();
            registry.Value.CompleteChallenge(first.ChallengeId, Sign(key, first), originalPlayerId);

            PlayerAuthenticationChallenge second = registry.Value.BeginChallenge(publicKey);
            Assert.Throws<CryptographicException>(() =>
                registry.Value.CompleteChallenge(second.ChallengeId, Sign(key, second), Guid.NewGuid()));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(publicKey);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RepeatedValidRegistration_ReturnsSamePlayerId()
    {
        string directory = CreateTemporaryDirectory();
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] publicKey = key.ExportSubjectPublicKeyInfo();
        try
        {
            using var registry = new TestRegistry(Path.Combine(directory, "players.json"));
            PlayerAuthenticationChallenge first = registry.Value.BeginChallenge(publicKey);
            Guid playerId = registry.Value.CompleteChallenge(first.ChallengeId, Sign(key, first)).PlayerId;
            PlayerAuthenticationChallenge second = registry.Value.BeginChallenge(publicKey);
            Guid sameId = registry.Value.CompleteChallenge(second.ChallengeId, Sign(key, second)).PlayerId;
            Assert.Equal(playerId, sameId);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(publicKey);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ExpiredChallenge_IsRejected()
    {
        string directory = CreateTemporaryDirectory();
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] publicKey = key.ExportSubjectPublicKeyInfo();
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        try
        {
            using var registry = new TestRegistry(Path.Combine(directory, "players.json"), clock);
            PlayerAuthenticationChallenge challenge = registry.Value.BeginChallenge(publicKey);
            byte[] signature = Sign(key, challenge);
            clock.Advance(TimeSpan.FromSeconds(31));
            Assert.Throws<CryptographicException>(
                () => registry.Value.CompleteChallenge(challenge.ChallengeId, signature));
            Assert.False(registry.Value.TryGetPlayerId(publicKey, out _));
            CryptographicOperations.ZeroMemory(signature);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(publicKey);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void NonP256Key_IsRejected()
    {
        string directory = CreateTemporaryDirectory();
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        byte[] publicKey = key.ExportSubjectPublicKeyInfo();
        try
        {
            using var registry = new TestRegistry(Path.Combine(directory, "players.json"));
            Assert.Throws<CryptographicException>(() => registry.Value.BeginChallenge(publicKey));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(publicKey);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static byte[] Sign(ECDsa key, PlayerAuthenticationChallenge challenge)
    {
        byte[] nonce = Convert.FromBase64String(challenge.Nonce);
        byte[] domain = Encoding.UTF8.GetBytes("Starforge.PlayerAuth.v1\n");
        byte[] id = Encoding.ASCII.GetBytes(challenge.ChallengeId.ToString("D"));
        byte[] payload = new byte[domain.Length + id.Length + 1 + nonce.Length];
        domain.CopyTo(payload, 0);
        id.CopyTo(payload, domain.Length);
        payload[domain.Length + id.Length] = (byte)'\n';
        nonce.CopyTo(payload, domain.Length + id.Length + 1);
        try
        {
            return key.SignData(
                payload,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(domain);
            CryptographicOperations.ZeroMemory(id);
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "starforge-player-auth-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class TestRegistry(string path, TimeProvider? timeProvider = null) : IDisposable
    {
        public PlayerIdentityRegistry Value { get; } = new(path, timeProvider);
        public void Dispose() { }
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialTime) : TimeProvider
    {
        private DateTimeOffset _now = initialTime;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan elapsed) => _now += elapsed;
    }
}
