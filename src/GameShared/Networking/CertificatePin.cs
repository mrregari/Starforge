using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace GameShared.Networking;

/// <summary>Проверка TLS-сертификата сервера по точному SHA-256 pin.</summary>
public static class CertificatePin
{
    /// <summary>Возвращает SHA-256 отпечаток DER-сертификата в виде 64 hex-символов.</summary>
    public static string Compute(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return Compute((X509Certificate)certificate);
    }

    public static string Compute(X509Certificate certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        byte[] hash = SHA256.HashData(certificate.GetRawCertData());
        try { return Convert.ToHexString(hash); }
        finally { CryptographicOperations.ZeroMemory(hash); }
    }

    /// <summary>
    /// Точный pin является идентификатором сервера и допускает самоподписанную цепочку
    /// и несовпадение имени хоста. Сертификат обязан присутствовать и быть действующим по времени.
    /// </summary>
    public static bool Validate(
        X509Certificate? certificate,
        string? expectedSha256,
        SslPolicyErrors policyErrors)
    {
        if (certificate is null
            || string.IsNullOrWhiteSpace(expectedSha256)
            || (policyErrors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0)
            return false;

        if (certificate is X509Certificate2 certificate2)
        {
            DateTime utcNow = DateTime.UtcNow;
            if (utcNow < certificate2.NotBefore.ToUniversalTime()
                || utcNow > certificate2.NotAfter.ToUniversalTime())
                return false;
        }

        byte[] expected;
        try
        {
            string normalized = expectedSha256.Replace(":", "", StringComparison.Ordinal)
                .Replace("-", "", StringComparison.Ordinal)
                .Replace(" ", "", StringComparison.Ordinal)
                .Trim();
            if (normalized.Length != 64)
                return false;
            expected = Convert.FromHexString(normalized);
        }
        catch (FormatException)
        {
            return false;
        }

        try
        {
            byte[] actual = SHA256.HashData(certificate.GetRawCertData());
            try { return CryptographicOperations.FixedTimeEquals(actual, expected); }
            finally { CryptographicOperations.ZeroMemory(actual); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expected);
        }
    }
}
