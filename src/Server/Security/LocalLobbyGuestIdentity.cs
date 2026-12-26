using System.Security.Cryptography;
using System.Text;

namespace Starforge.Server.Security;

/// <summary>
/// Derives stable, save-scoped identities for friends admitted to a Porthole-shared
/// local lobby. The nickname is not a credential; Porthole's per-port approval is
/// the admission boundary. The secret never leaves the host's save directory.
/// </summary>
public static class LocalLobbyGuestIdentity
{
    private const string IdentityDomain = "Starforge local lobby guest identity v1\0";

    public static Guid CreatePlayerId(ReadOnlySpan<byte> key, string displayName)
    {
        if (key.Length != ServerSecretStore.KeySizeBytes)
            throw new ArgumentException(
                $"Ключ гостевых пилотов должен содержать ровно {ServerSecretStore.KeySizeBytes} байта.",
                nameof(key));
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);

        string normalizedName = displayName.Trim().Normalize(NormalizationForm.FormKC).ToUpperInvariant();
        if (normalizedName.Length is < 2 or > 24 || normalizedName.Any(char.IsControl))
            throw new ArgumentException("Ник гостевого пилота должен содержать 2–24 символа.", nameof(displayName));

        byte[] material = Encoding.UTF8.GetBytes(IdentityDomain + normalizedName);
        byte[] digest = HMACSHA256.HashData(key, material);
        try
        {
            // Guid uses 16 bytes. Set RFC 4122 version/variant bits to make the value
            // recognizable as a deterministic, name-based UUID without exposing the key.
            digest[6] = (byte)((digest[6] & 0x0F) | 0x50);
            digest[8] = (byte)((digest[8] & 0x3F) | 0x80);
            Guid playerId = new(digest.AsSpan(0, 16));
            return playerId == Guid.Empty
                ? throw new CryptographicException("Не удалось создать идентификатор гостевого пилота.")
                : playerId;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(material);
            CryptographicOperations.ZeroMemory(digest);
        }
    }
}
