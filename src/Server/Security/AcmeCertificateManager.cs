using System.Net.Mail;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Certes;
using Certes.Acme;
using Certes.Acme.Resource;

namespace Starforge.Server.Security;

/// <summary>Параметры публичного ACME TLS. Если домен не задан, сервер использует локальный self-signed режим.</summary>
public sealed record AcmeTlsOptions(string Domain, string Email, bool UseStaging, string? WebRoot)
{
    public const string DomainVariableName = "STARFORGE_ACME_DOMAIN";
    public const string EmailVariableName = "STARFORGE_ACME_EMAIL";
    public const string StagingVariableName = "STARFORGE_ACME_STAGING";
    public const string WebRootVariableName = "STARFORGE_ACME_WEBROOT";

    public static AcmeTlsOptions? FromEnvironment()
    {
        string? configuredDomain = Environment.GetEnvironmentVariable(DomainVariableName);
        if (string.IsNullOrWhiteSpace(configuredDomain))
            return null;

        string domain;
        try { domain = new System.Globalization.IdnMapping().GetAscii(configuredDomain.Trim().TrimEnd('.')).ToLowerInvariant(); }
        catch (ArgumentException exception)
        {
            throw new InvalidOperationException($"{DomainVariableName} содержит некорректное DNS-имя.", exception);
        }

        if (Uri.CheckHostName(domain) != UriHostNameType.Dns
            || domain.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || domain.Contains('*'))
            throw new InvalidOperationException($"{DomainVariableName} должен содержать публичное DNS-имя, не localhost, IP или wildcard.");

        string email = Environment.GetEnvironmentVariable(EmailVariableName) ?? "";
        try { _ = new MailAddress(email); }
        catch (FormatException exception)
        {
            throw new InvalidOperationException($"{EmailVariableName} должен содержать действительный адрес электронной почты.", exception);
        }

        bool staging = false;
        string? configuredStaging = Environment.GetEnvironmentVariable(StagingVariableName);
        if (!string.IsNullOrWhiteSpace(configuredStaging)
            && !bool.TryParse(configuredStaging, out staging))
            throw new InvalidOperationException($"{StagingVariableName} должен быть true или false.");

        string? webRoot = Environment.GetEnvironmentVariable(WebRootVariableName);
        return new AcmeTlsOptions(
            domain,
            email,
            staging,
            string.IsNullOrWhiteSpace(webRoot) ? null : Path.GetFullPath(webRoot));
    }
}

/// <summary>
/// Получает TLS-сертификат через ACME HTTP-01 и обновляет его до истечения срока действия.
/// Для HTTP-01 требуется публичный DNS и входящий TCP/80.
/// </summary>
public sealed class AcmeCertificateManager(
    string dataDirectory,
    AcmeTlsOptions options,
    TlsServerCertificateProvider certificateProvider)
{
    private static readonly TimeSpan RenewalWindow = TimeSpan.FromDays(30);
    private static readonly TimeSpan RenewalCheckInterval = TimeSpan.FromHours(12);
    private const UnixFileMode PrivateDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly string _dataDirectory = Path.GetFullPath(dataDirectory);
    private readonly AcmeTlsOptions _options = options ?? throw new ArgumentNullException(nameof(options));
    private readonly TlsServerCertificateProvider _certificateProvider =
        certificateProvider ?? throw new ArgumentNullException(nameof(certificateProvider));

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        X509Certificate2 current = _certificateProvider.CurrentCertificate;
        if (IsCurrentCertificateTrusted()
            && current.NotAfter.ToUniversalTime() - DateTime.UtcNow > RenewalWindow)
        {
            Console.WriteLine($"ACME TLS: сертификат для {_options.Domain} действителен до {current.NotAfter.ToUniversalTime():u}.");
            return;
        }

        try
        {
            IAcmeContext acme = await CreateAcmeContextAsync(cancellationToken);
            await IssueAndInstallAsync(acme, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch when (IsCurrentCertificateTrusted()
            && current.NotAfter.ToUniversalTime() > DateTime.UtcNow)
        {
            Console.Error.WriteLine(
                $"ПРЕДУПРЕЖДЕНИЕ: ACME renewal не удался; продолжает использоваться прежний сертификат " +
                $"до {current.NotAfter.ToUniversalTime():u}. Повторная попытка будет выполнена автоматически.");
        }
    }

    public async Task RunRenewalLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(RenewalCheckInterval, cancellationToken);
            try
            {
                X509Certificate2 current = _certificateProvider.CurrentCertificate;
                bool due = !IsCurrentCertificateTrusted()
                    || current.NotAfter.ToUniversalTime() - DateTime.UtcNow <= RenewalWindow;

                if (!due)
                    continue;

                IAcmeContext acme = await CreateAcmeContextAsync(cancellationToken);
                await IssueAndInstallAsync(acme, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"ACME TLS renewal не удался; следующая попытка через 12 часов: {exception.Message}");
            }
        }
    }

    private async Task<IAcmeContext> CreateAcmeContextAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string securityDirectory = Path.Combine(_dataDirectory, "security");
        System.IO.Directory.CreateDirectory(securityDirectory);
        RestrictDirectory(securityDirectory);
        string accountKeyPath = Path.Combine(securityDirectory, "acme-account-key.pem");

        IKey accountKey;
        if (File.Exists(accountKeyPath))
        {
            RestrictFile(accountKeyPath);
            accountKey = KeyFactory.FromPem(await File.ReadAllTextAsync(accountKeyPath, cancellationToken));
        }
        else
        {
            IKey generatedKey = KeyFactory.NewKey(KeyAlgorithm.ES256);
            await WritePrivateFileAsync(accountKeyPath, generatedKey.ToPem(), cancellationToken);
            // При параллельном старте используем ключ, который действительно оказался на диске.
            accountKey = KeyFactory.FromPem(await File.ReadAllTextAsync(accountKeyPath, cancellationToken));
        }

        Uri directory = _options.UseStaging
            ? WellKnownServers.LetsEncryptStagingV2
            : WellKnownServers.LetsEncryptV2;
        var acme = new AcmeContext(directory, accountKey);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await acme.Account();
        }
        catch (AcmeRequestException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await acme.NewAccount(_options.Email, termsOfServiceAgreed: true);
        }

        return acme;
    }

    private async Task IssueAndInstallAsync(IAcmeContext acme, CancellationToken cancellationToken)
    {
        Console.WriteLine($"ACME TLS: запрашивается сертификат для {_options.Domain} " +
            $"({_options.UseStaging switch { true => "staging", false => "production" }}).");

        cancellationToken.ThrowIfCancellationRequested();
        var order = await acme.NewOrder(new[] { _options.Domain });
        var challengeLeases = new List<IDisposable>();
        await using var challengeServer = new AcmeHttpChallengeServer(_options.Domain, _options.WebRoot);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (IAuthorizationContext authorization in await order.Authorizations())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var resource = await authorization.Resource();
                if (resource.Status == Certes.Acme.Resource.AuthorizationStatus.Valid)
                    continue;

                IChallengeContext challenge = await authorization.Http()
                    ?? throw new InvalidOperationException("ACME CA не предложил HTTP-01 challenge.");

                if (challengeLeases.Count == 0)
                    challengeServer.Start();

                challengeLeases.Add(challengeServer.Publish(challenge.Token, challenge.KeyAuthz));
                cancellationToken.ThrowIfCancellationRequested();
                await challenge.Validate();
                cancellationToken.ThrowIfCancellationRequested();
            }

            IKey certificateKey = KeyFactory.NewKey(KeyAlgorithm.ES256);
            var certificateChain = await order.Generate(
                new CsrInfo { CommonName = _options.Domain },
                certificateKey,
                preferredChain: null,
                retryCount: 120);

            cancellationToken.ThrowIfCancellationRequested();
            string fullChainPem = string.Join(
                Environment.NewLine,
                new[] { certificateChain.Certificate.ToPem() }
                    .Concat(certificateChain.Issuers.Select(issuer => issuer.ToPem())));

            string pfxPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            byte[] pfx = certificateChain.ToPfx(certificateKey).Build("Starforge Server", pfxPassword);
            try
            {
                using X509Certificate2 issued = X509CertificateLoader.LoadPkcs12(
                    pfx,
                    pfxPassword,
                    X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
                TlsServerCertificateStore.ValidateIssuedCertificate(issued, _options.Domain);
                EnsureTrustedChain(issued, fullChainPem, allowUntrustedRoot: _options.UseStaging);
                _certificateProvider.InstallIssued(issued, fullChainPem, _options.Domain);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pfx);
                pfxPassword = string.Empty;
            }

            Console.WriteLine(
                $"ACME TLS: сертификат установлен. SHA-256: " +
                $"{GameShared.Networking.CertificatePin.Compute(_certificateProvider.CurrentCertificate)}; " +
                $"действителен до {_certificateProvider.CurrentCertificate.NotAfter.ToUniversalTime():u}.");
        }
        finally
        {
            foreach (IDisposable lease in challengeLeases)
                lease.Dispose();
        }
    }

    private bool IsCurrentCertificateTrusted()
    {
        X509Certificate2Collection intermediates = TlsServerCertificateStore.LoadIntermediates(_dataDirectory);
        try
        {
            return IsTrustedForDomain(
                _certificateProvider.CurrentCertificate,
                _options.Domain,
                intermediates,
                allowUntrustedRoot: _options.UseStaging);
        }
        finally
        {
            foreach (X509Certificate2 certificate in intermediates)
                certificate.Dispose();
        }
    }

    private static bool IsTrustedForDomain(
        X509Certificate2 certificate,
        string domain,
        X509Certificate2Collection intermediates,
        bool allowUntrustedRoot)
    {
        try
        {
            TlsServerCertificateStore.ValidateIssuedCertificate(certificate, domain);
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationFlags = allowUntrustedRoot
                ? X509VerificationFlags.AllowUnknownCertificateAuthority
                : X509VerificationFlags.NoFlag;
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.System;
            foreach (X509Certificate2 intermediate in intermediates)
                chain.ChainPolicy.ExtraStore.Add(intermediate);
            return chain.Build(certificate);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private void EnsureTrustedChain(X509Certificate2 leaf, string fullChainPem, bool allowUntrustedRoot)
    {
        var certificates = new X509Certificate2Collection();
        certificates.ImportFromPem(fullChainPem);
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = allowUntrustedRoot
            ? X509VerificationFlags.AllowUnknownCertificateAuthority
            : X509VerificationFlags.NoFlag;
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.System;
        foreach (X509Certificate2 certificate in certificates)
        {
            if (!CryptographicOperations.FixedTimeEquals(certificate.RawData, leaf.RawData))
                chain.ChainPolicy.ExtraStore.Add(certificate);
        }

        try
        {
            bool built = chain.Build(leaf);
            if (!built)
                throw new CryptographicException(
                    "ACME certificate chain is not valid for the selected CA environment: " +
                    string.Join("; ", chain.ChainStatus.Select(status => status.StatusInformation.Trim())));
        }
        finally
        {
            foreach (X509Certificate2 certificate in certificates)
                certificate.Dispose();
        }
    }

    private static async Task WritePrivateFileAsync(
        string path,
        string content,
        CancellationToken cancellationToken)
    {
        string directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("Не удалось определить каталог ACME-аккаунта.");
        System.IO.Directory.CreateDirectory(directory);
        RestrictDirectory(directory);
        string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(content);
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
            await using (var stream = new FileStream(temporaryPath, options))
            {
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            try { File.Move(temporaryPath, path); }
            catch (IOException) when (File.Exists(path)) { }
            RestrictFile(path);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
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
