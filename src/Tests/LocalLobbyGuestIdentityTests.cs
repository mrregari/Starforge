using System.Security.Cryptography;
using System.Text;
using Starforge.Server.Security;
using Xunit;

namespace Starforge.Tests;

public sealed class LocalLobbyGuestIdentityTests
{
    [Fact]
    public void SameHostAndNicknameProduceStableIdentity()
    {
        byte[] key = SHA256.HashData(Encoding.UTF8.GetBytes("host save key"));
        Guid first = LocalLobbyGuestIdentity.CreatePlayerId(key, "Friend");
        Guid second = LocalLobbyGuestIdentity.CreatePlayerId(key, " friend ");

        Assert.Equal(first, second);
        Assert.NotEqual(Guid.Empty, first);
    }

    [Fact]
    public void DifferentHostKeysProduceDifferentIdentities()
    {
        byte[] firstKey = SHA256.HashData(Encoding.UTF8.GetBytes("first host"));
        byte[] secondKey = SHA256.HashData(Encoding.UTF8.GetBytes("second host"));

        Assert.NotEqual(
            LocalLobbyGuestIdentity.CreatePlayerId(firstKey, "Friend"),
            LocalLobbyGuestIdentity.CreatePlayerId(secondKey, "Friend"));
    }

    [Fact]
    public void DifferentNicknamesProduceDifferentIdentities()
    {
        byte[] key = SHA256.HashData(Encoding.UTF8.GetBytes("host save key"));

        Assert.NotEqual(
            LocalLobbyGuestIdentity.CreatePlayerId(key, "Friend One"),
            LocalLobbyGuestIdentity.CreatePlayerId(key, "Friend Two"));
    }

    [Fact]
    public void InvalidKeyOrNicknameIsRejected()
    {
        Assert.Throws<ArgumentException>(() => LocalLobbyGuestIdentity.CreatePlayerId([], "Friend"));
        byte[] key = SHA256.HashData(Encoding.UTF8.GetBytes("host save key"));
        Assert.Throws<ArgumentException>(() => LocalLobbyGuestIdentity.CreatePlayerId(key, "x"));
    }
}
