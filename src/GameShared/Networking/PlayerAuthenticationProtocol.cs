using System.Security.Cryptography;
using System.Text;

namespace GameShared.Networking;

/// <summary>Общий формат данных, подписываемых клиентом при аутентификации.</summary>
public static class PlayerAuthenticationProtocol
{
    private static readonly byte[] SignatureDomain = Encoding.UTF8.GetBytes("Starforge.PlayerAuth.v1\n");

    public static byte[] BuildSignedPayload(Guid challengeId, string nonceBase64)
    {
        if (challengeId == Guid.Empty)
            throw new CryptographicException("Идентификатор challenge пуст.");

        byte[] nonce;
        try { nonce = Convert.FromBase64String(nonceBase64); }
        catch (FormatException exception) { throw new CryptographicException("Nonce challenge повреждён.", exception); }

        if (nonce.Length != 32)
        {
            CryptographicOperations.ZeroMemory(nonce);
            throw new CryptographicException("Nonce challenge должен содержать 32 байта.");
        }

        byte[] id = Encoding.ASCII.GetBytes(challengeId.ToString("D"));
        byte[] payload = new byte[SignatureDomain.Length + id.Length + 1 + nonce.Length];
        SignatureDomain.CopyTo(payload, 0);
        id.CopyTo(payload, SignatureDomain.Length);
        payload[SignatureDomain.Length + id.Length] = (byte)'\n';
        nonce.CopyTo(payload, SignatureDomain.Length + id.Length + 1);
        CryptographicOperations.ZeroMemory(id);
        CryptographicOperations.ZeroMemory(nonce);
        return payload;
    }
}
