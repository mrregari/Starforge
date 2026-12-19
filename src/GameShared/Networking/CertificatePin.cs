using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Security;

namespace GameShared.Networking;

/// <summary>Проверка TLS-сертификата сервера по явно переданному SHA-256 pin.</summary>
public static class CertificatePin
{
    /// <summary>Возвращает SHA-256 отпечаток DER-сертификата в виде 64 hex-символов.</summary>
    public static string Compute(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return Convert.ToHexString(SHA256.HashData(certificate.RawData));
    }

    /// <summary>
    /// Разрешает самоподписанный сертификат только при точном pin совпадении.
    /// Ошибки имени хоста и отсутствие сертификата всегда отклоняются.
    /// </summary>
    public static bool Validate(
        X509Certificate? certificate,
        string? expectedSha256,
        SslPolicyErrors policyErrors)
    {
        if (certificate is null
            || string.IsNullOrWhiteSpace(expectedSha256)
            || (policyErrors & (SslPolicyErrors.RemoteCertificateNameMismatch
                | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0)
            return false;

        byte[] expected;
        try
        {
            string normalized = expectedSha256.Replace(":", "", StringComparison.Ordinal)
                .Replace("-", "", StringComparison.Ordinal)
                .Replace(" ", "", StringComparison.Ordinal);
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
