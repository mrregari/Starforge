using System.Security.Cryptography;
using GameShared.Security;
using Xunit;

namespace Starforge.Tests;

public sealed class PlayerKeyPairStoreTests
{
    [Fact]
    public void LoadOrCreate_ReusesSameP256Identity()
    {
        string directory = Path.Combine(Path.GetTempPath(), "Starforge.KeyTests", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "identity.pk8");
        try
        {
            byte[] firstPublicKey;
            using (ECDsa first = PlayerKeyPairStore.LoadOrCreate(path))
                firstPublicKey = first.ExportSubjectPublicKeyInfo();

            using ECDsa second = PlayerKeyPairStore.LoadOrCreate(path);
            Assert.Equal(firstPublicKey, second.ExportSubjectPublicKeyInfo());
            Assert.Equal(256, second.KeySize);

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                UnixFileMode mode = File.GetUnixFileMode(path);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
                UnixFileMode directoryMode = File.GetUnixFileMode(directory);
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    directoryMode);
            }

            CryptographicOperations.ZeroMemory(firstPublicKey);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void LoadOrCreate_RejectsCorruptKeyFile()
    {
        string directory = Path.Combine(Path.GetTempPath(), "Starforge.KeyTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "identity.pk8");
        try
        {
            File.WriteAllBytes(path, [1, 2, 3, 4]);
            Assert.ThrowsAny<CryptographicException>(() => PlayerKeyPairStore.LoadOrCreate(path));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
