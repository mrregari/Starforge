using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Starforge.Server.Security;

/// <summary>
/// Постоянная TLS-идентичность сервера. При первом запуске создаёт self-signed сертификат,
/// а затем использует тот же сертификат и закрытый ключ между перезапусками.
/// </summary>
public static class TlsServerCertificateStore
{
    private static readonly byte[] Magic = "SFGTLS01"u8.ToArray();
    private const int EnvelopeVersion = 1;
    private const int HeaderSize = 8 + 4 + 1 + 4 + 4;
    private const int MaximumCertificateBytes = 32 * 1024;
    private const int MaximumPrivateKeyBytes = 32 * 1024;
    private const int MaximumFileBytes = HeaderSize + MaximumCertificateBytes + MaximumPrivateKeyBytes;

    private const byte RsaKey = 1;
    private const byte EcdsaKey = 2;

    private const UnixFileMode PrivateDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly object Sync = new();

    public static string GetIdentityPath(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return Path.Combine(Path.GetFullPath(dataDirectory), "security", "server-identity.bin");
    }

    /// <summary>
    /// Если задан старый PFX, переносит его в локальный формат без смены сертификата.
    /// После миграции STARFORGE_TLS_CERT_PATH/PASSWORD больше не нужны.
    /// </summary>
    public static X509Certificate2 LoadOrCreate(
        string dataDirectory,
        string? legacyPfxPath = null,
        string? legacyPfxPassword = null)
    {
        string identityPath = GetIdentityPath(dataDirectory);
        lock (Sync)
        {
            if (File.Exists(identityPath))
                return Load(identityPath);

            if (!string.IsNullOrWhiteSpace(legacyPfxPassword)
                && string.IsNullOrWhiteSpace(legacyPfxPath))
                throw new InvalidOperationException(
                    "Задан STARFORGE_TLS_CERT_PASSWORD, но STARFORGE_TLS_CERT_PATH отсутствует.");

            X509Certificate2 sourceCertificate;
            bool migratedLegacyPfx = !string.IsNullOrWhiteSpace(legacyPfxPath);
            if (migratedLegacyPfx)
            {
                sourceCertificate = X509CertificateLoader.LoadPkcs12FromFile(
                    legacyPfxPath!,
                    legacyPfxPassword,
                    X509KeyStorageFlags.EphemeralKeySet);
                if (!sourceCertificate.HasPrivateKey)
                {
                    sourceCertificate.Dispose();
                    throw new CryptographicException("Старый TLS PFX не содержит закрытый ключ.");
                }
            }
            else
            {
                sourceCertificate = CreateSelfSignedCertificate();
            }

            using (sourceCertificate)
                Persist(identityPath, sourceCertificate);

            Console.WriteLine(migratedLegacyPfx
                ? "Существующий TLS PFX перенесён в локальное хранилище идентичности сервера."
                : "Создан новый самоподписанный TLS-сертификат сервера.");

            return Load(identityPath);
        }
    }

    private static X509Certificate2 CreateSelfSignedCertificate()
    {
        using RSA rsa = RSA.Create(3072);
        var request = new CertificateRequest(
            "CN=Starforge Server",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, critical: true));
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                critical: true));

        var usages = new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") };
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(usages, critical: true));

        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        names.AddIpAddress(IPAddress.IPv6Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(
            new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        DateTimeOffset now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(5));
    }

    private static void Persist(string path, X509Certificate2 certificate)
    {
        byte[] envelope = Encode(certificate);
        string directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("Не удалось определить каталог TLS-идентичности.");
        Directory.CreateDirectory(directory);
        RestrictDirectory(directory);

        string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.WriteThrough
            };
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                options.UnixCreateMode = PrivateFileMode;

            using (var stream = new FileStream(temporaryPath, options))
            {
                stream.Write(envelope);
                stream.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(temporaryPath, path);
            }
            catch (IOException) when (File.Exists(path))
            {
                // При одновременном первом запуске используется файл, созданный победившим процессом.
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(envelope);
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static byte[] Encode(X509Certificate2 certificate)
    {
        if (!certificate.HasPrivateKey)
            throw new CryptographicException("TLS-сертификат должен содержать закрытый ключ.");

        byte algorithm;
        byte[] privateKey;
        using (RSA? rsa = certificate.GetRSAPrivateKey())
        {
            if (rsa is not null)
            {
                algorithm = RsaKey;
                privateKey = rsa.ExportPkcs8PrivateKey();
            }
            else
            {
                using ECDsa? ecdsa = certificate.GetECDsaPrivateKey();
                if (ecdsa is null)
                    throw new CryptographicException("Поддерживаются только RSA- и ECDSA-ключи TLS-сертификата.");

                algorithm = EcdsaKey;
                privateKey = ecdsa.ExportPkcs8PrivateKey();
            }
        }

        byte[] publicCertificate = certificate.RawData;
        try
        {
            if (publicCertificate.Length is <= 0 or > MaximumCertificateBytes
                || privateKey.Length is <= 0 or > MaximumPrivateKeyBytes)
                throw new InvalidDataException("Сертификат или закрытый ключ превышает допустимый размер.");

            byte[] envelope = new byte[HeaderSize + publicCertificate.Length + privateKey.Length];
            Magic.CopyTo(envelope, 0);
            BinaryPrimitives.WriteInt32LittleEndian(envelope.AsSpan(8, 4), EnvelopeVersion);
            envelope[12] = algorithm;
            BinaryPrimitives.WriteInt32LittleEndian(envelope.AsSpan(13, 4), publicCertificate.Length);
            BinaryPrimitives.WriteInt32LittleEndian(envelope.AsSpan(17, 4), privateKey.Length);
            publicCertificate.CopyTo(envelope, HeaderSize);
            privateKey.CopyTo(envelope, HeaderSize + publicCertificate.Length);
            return envelope;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateKey);
            CryptographicOperations.ZeroMemory(publicCertificate);
        }
    }

    private static X509Certificate2 Load(string path)
    {
        string directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("Не удалось определить каталог TLS-идентичности.");
        RestrictDirectory(directory);
        RestrictFile(path);

        var info = new FileInfo(path);
        if (info.Length < HeaderSize || info.Length > MaximumFileBytes)
            throw new InvalidDataException("Файл TLS-идентичности имеет недопустимый размер.");

        byte[] envelope = File.ReadAllBytes(path);
        byte[]? certificateBytes = null;
        byte[]? privateKeyBytes = null;
        try
        {
            ReadOnlySpan<byte> header = envelope.AsSpan(0, HeaderSize);
            if (!CryptographicOperations.FixedTimeEquals(header[..8], Magic)
                || BinaryPrimitives.ReadInt32LittleEndian(header.Slice(8, 4)) != EnvelopeVersion)
                throw new InvalidDataException("Неизвестный формат TLS-идентичности.");

            byte algorithm = header[12];
            int certificateLength = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(13, 4));
            int privateKeyLength = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(17, 4));
            if (certificateLength is <= 0 or > MaximumCertificateBytes
                || privateKeyLength is <= 0 or > MaximumPrivateKeyBytes
                || envelope.Length != HeaderSize + certificateLength + privateKeyLength)
                throw new InvalidDataException("Длина сертификата или закрытого ключа некорректна.");

            certificateBytes = envelope.AsSpan(HeaderSize, certificateLength).ToArray();
            privateKeyBytes = envelope.AsSpan(HeaderSize + certificateLength, privateKeyLength).ToArray();

            using X509Certificate2 publicCertificate =
                X509CertificateLoader.LoadCertificate(certificateBytes);

            X509Certificate2 certificate;
            if (algorithm == RsaKey)
            {
                using RSA rsa = RSA.Create();
                rsa.ImportPkcs8PrivateKey(privateKeyBytes, out int bytesRead);
                if (bytesRead != privateKeyBytes.Length)
                    throw new CryptographicException("Закрытый RSA-ключ содержит лишние данные.");
                certificate = publicCertificate.CopyWithPrivateKey(rsa);
            }
            else if (algorithm == EcdsaKey)
            {
                using ECDsa ecdsa = ECDsa.Create();
                ecdsa.ImportPkcs8PrivateKey(privateKeyBytes, out int bytesRead);
                if (bytesRead != privateKeyBytes.Length)
                    throw new CryptographicException("Закрытый ECDSA-ключ содержит лишние данные.");
                certificate = publicCertificate.CopyWithPrivateKey(ecdsa);
            }
            else
            {
                throw new InvalidDataException("Неизвестный тип закрытого TLS-ключа.");
            }

            if (!certificate.HasPrivateKey)
            {
                certificate.Dispose();
                throw new CryptographicException("TLS-сертификат восстановлен без закрытого ключа.");
            }

            DateTime utcNow = DateTime.UtcNow;
            if (utcNow < certificate.NotBefore.ToUniversalTime()
                || utcNow > certificate.NotAfter.ToUniversalTime())
            {
                certificate.Dispose();
                throw new CryptographicException("Сохранённый TLS-сертификат ещё не действует или уже истёк.");
            }

            return certificate;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(envelope);
            if (certificateBytes is not null)
                CryptographicOperations.ZeroMemory(certificateBytes);
            if (privateKeyBytes is not null)
                CryptographicOperations.ZeroMemory(privateKeyBytes);
        }
    }

    private static void RestrictDirectory(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(path, PrivateDirectoryMode);
    }

    private static void RestrictFile(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(path, PrivateFileMode);
    }
}
